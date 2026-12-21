using System.Security.Cryptography;
using System.Text;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Store.Services;

/// <summary>
/// Customer policies (Privacy Policy + Ordering Terms): one draft row and
/// immutable published versions per store/kind, with a CurrentVersionId
/// publication pointer on the draft row. Publish moves the pointer to a
/// new version; unpublish clears it (history retained); restore points it
/// at an older version (no new version). Every public/profile/table/
/// consent read resolves the pointer, never merely the latest version.
///
/// Concurrency: draft-save and publish accept an optional
/// ExpectedConcurrencyStamp (the DraftConcurrencyStamp from the
/// management document; all-zero Guid when no draft row exists yet). A
/// mismatch answers 409 store.policy_conflict instead of silently
/// overwriting another manager. DELIBERATE (review F-5, recorded): the
/// stamp stays OPTIONAL — an omitted/null/blank stamp means no check
/// (last-write-wins) for legacy/other clients; the shipped FE always
/// sends it, so the real journey is protected, and a lost DB race still
/// answers 409, never 500. Making it required is a contract break to
/// decide separately, not a silent tightening. Writes run in a transaction under a
/// per-store/kind PostgreSQL advisory lock (the same key order placement
/// takes for its consent re-read), and a lost unique/concurrency race
/// also maps to store.policy_conflict — never a 500.
///
/// Publish gating stays store.manage (tenant-only re-checked on every
/// write, D-153: branch-only holders can never publish store-wide legal
/// text). Privacy acceptance is deliberately NOT snapshotted on orders
/// (coordinator default); only Ordering Terms consent is. Custom-domain
/// shop policy routes are deferred.
/// </summary>
public sealed partial class StoreService
{
    private const int CustomerPolicyMaxLength = 40_000;
    private const string PolicyConflictCode = "store.policy_conflict";
    private const string PolicyConflictMessage =
        "This policy was changed by someone else. Reload it and try again.";

    public async Task<StoreResult<CustomerPoliciesManagementDto>> GetCustomerPoliciesAsync(CancellationToken ct = default)
    {
        if (await GuardTenantAsync<CustomerPoliciesManagementDto>(StorePermissionNames.View, false, ct) is { } denied) return denied;
        if (await GuardTenantOnlyAsync<CustomerPoliciesManagementDto>(StorePermissionNames.View, ct) is { } tenantOnly) return tenantOnly;
        if (CurrentTenantId is not { } tenantId) return Fail<CustomerPoliciesManagementDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<CustomerPoliciesManagementDto>(tenantId, ct) is { } suspended) return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return Fail<CustomerPoliciesManagementDto>("store.not_found", "This tenant has no store yet.", 404);
        var policies = await _db.CustomerPolicies.AsNoTracking().Where(x => x.StoreId == store.Id).ToListAsync(ct);
        var versions = await _db.CustomerPolicyVersions.AsNoTracking().Where(x => x.StoreId == store.Id)
            .OrderByDescending(x => x.Version).ToListAsync(ct);
        return StoreResult<CustomerPoliciesManagementDto>.Success(new(
            Document(CustomerPolicyKind.PrivacyPolicy, policies, versions),
            Document(CustomerPolicyKind.OrderingTerms, policies, versions)));
    }

    public async Task<StoreResult<CustomerPolicyDocumentDto>> SaveCustomerPolicyDraftAsync(
        CustomerPolicyKind kind, SaveCustomerPolicyDraftRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<CustomerPolicyDocumentDto>(StorePermissionNames.Manage, true, ct) is { } denied) return denied;
        if (await GuardTenantOnlyAsync<CustomerPolicyDocumentDto>(StorePermissionNames.Manage, ct) is { } tenantOnly) return tenantOnly;
        if (CurrentTenantId is not { } tenantId) return Fail<CustomerPolicyDocumentDto>("tenant.required", "A resolved tenant is required.", 400);
        if (!Enum.IsDefined(kind) || request is null || request.Content is null)
            return Fail<CustomerPolicyDocumentDto>("store.validation", "Choose a policy and provide its text.");
        if (request.Content.Length > CustomerPolicyMaxLength
            || request.Content.Any(c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t')
            || request.Content.Contains('<'))
            return Fail<CustomerPolicyDocumentDto>("store.validation", "Use plain text without HTML, up to 40,000 characters.");
        // Bidi controls / zero-width / invisible format characters
        // (incl. U+061C Arabic letter mark, U+2060 word joiner, U+00AD
        // soft hyphen) can visually reorder or hide legal text
        // (spoofing); reject plainly, never silently strip.
        if (request.Content.Any(IsBidiOrZeroWidth))
            return Fail<CustomerPolicyDocumentDto>("store.validation",
                "Remove hidden or direction-changing characters from the text and try again.");
        if (await GuardTenantActiveAsync<CustomerPolicyDocumentDto>(tenantId, ct) is { } suspended) return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return Fail<CustomerPolicyDocumentDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<CustomerPolicyDocumentDto>(store) is { } closed) return closed;

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await TakeCustomerPolicyLockAsync(store.Id, kind, ct);
        var row = await _db.CustomerPolicies.FirstOrDefaultAsync(x => x.StoreId == store.Id && x.Kind == kind, ct);
        if (StampMismatch(row, request.ExpectedConcurrencyStamp))
            return await RollbackPolicyAsync<CustomerPolicyDocumentDto>(tx, ct);
        if (row is null)
        {
            row = new StoreCustomerPolicy { Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store.Id, Kind = kind };
            _db.CustomerPolicies.Add(row);
        }
        // Trim on save so the draft the manager previews is byte-identical
        // to what publish hashes and customers accept.
        row.DraftContent = request.Content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        row.DraftUpdatedAtUtc = UtcNow;
        row.DraftUpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
        StageAudit(store, "store.customer_policy_draft_saved", $"Kind: {kind}.");
        if (await TrySavePolicyAsync<CustomerPolicyDocumentDto>(ct) is { } conflict)
        {
            await tx.RollbackAsync(ct);
            return conflict;
        }
        await tx.CommitAsync(ct);
        return StoreResult<CustomerPolicyDocumentDto>.Success(await LoadDocumentAsync(store.Id, kind, ct));
    }

    public async Task<StoreResult<PublishCustomerPolicyResultDto>> PublishCustomerPolicyAsync(
        CustomerPolicyKind kind, PublishCustomerPolicyRequest? request = null, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<PublishCustomerPolicyResultDto>(StorePermissionNames.Manage, true, ct) is { } denied) return denied;
        if (await GuardTenantOnlyAsync<PublishCustomerPolicyResultDto>(StorePermissionNames.Manage, ct) is { } tenantOnly) return tenantOnly;
        if (CurrentTenantId is not { } tenantId) return Fail<PublishCustomerPolicyResultDto>("tenant.required", "A resolved tenant is required.", 400);
        if (!Enum.IsDefined(kind)) return Fail<PublishCustomerPolicyResultDto>("store.validation", "Choose a valid policy.");
        if (await GuardTenantActiveAsync<PublishCustomerPolicyResultDto>(tenantId, ct) is { } suspended) return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return Fail<PublishCustomerPolicyResultDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<PublishCustomerPolicyResultDto>(store) is { } closed) return closed;

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await TakeCustomerPolicyLockAsync(store.Id, kind, ct);
        var policy = await _db.CustomerPolicies.FirstOrDefaultAsync(x => x.StoreId == store.Id && x.Kind == kind, ct);
        if (StampMismatch(policy, request?.ExpectedConcurrencyStamp))
            return await RollbackPolicyAsync<PublishCustomerPolicyResultDto>(tx, ct);
        var content = policy?.DraftContent?.Trim();
        if (string.IsNullOrWhiteSpace(content))
        {
            await tx.RollbackAsync(ct);
            return Fail<PublishCustomerPolicyResultDto>("store.policy_draft_required", "Add policy text to the draft before publishing.");
        }
        // Server-side placeholder guard (the editor's bracket rule,
        // mirrored): unfilled starter prompts must never go live via API.
        if (ContainsPlaceholder(content))
        {
            await tx.RollbackAsync(ct);
            return Fail<PublishCustomerPolicyResultDto>("store.policy_placeholder",
                "Replace the bracketed placeholder text with your shop's own words before publishing.");
        }
        var versions = await _db.CustomerPolicyVersions.AsNoTracking()
            .Where(x => x.StoreId == store.Id && x.Kind == kind)
            .OrderByDescending(x => x.Version).ToListAsync(ct);
        var current = versions.FirstOrDefault(x =>
            x.Id == policy!.CurrentVersionId && x.PolicyId == policy.Id);
        if (current is not null && string.Equals(current.Content, content, StringComparison.Ordinal))
        {
            // Identical-content republish is a no-op: no new version, no
            // stamp rotation, no audit row (nothing changed).
            await tx.RollbackAsync(ct);
            return StoreResult<PublishCustomerPolicyResultDto>.Success(new(
                kind, current.Version, current.Content, current.ContentSha256,
                current.PublishedAtUtc, Unchanged: true,
                policy!.ConcurrencyStamp.ToString()));
        }
        var bytes = Encoding.UTF8.GetBytes(content);
        var version = new StoreCustomerPolicyVersion
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store.Id, PolicyId = policy!.Id,
            Kind = kind, Version = (versions.FirstOrDefault()?.Version ?? 0) + 1, Content = content,
            ContentSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            PublishedAtUtc = UtcNow, PublishedBy = ActorId,
        };
        _db.CustomerPolicyVersions.Add(version);
        policy.CurrentVersionId = version.Id;
        policy.ConcurrencyStamp = Guid.NewGuid();
        StageAudit(store, "store.customer_policy_published", $"Kind: {kind}. Version: {version.Version}.");
        if (await TrySavePolicyAsync<PublishCustomerPolicyResultDto>(ct) is { } conflict)
        {
            await tx.RollbackAsync(ct);
            return conflict;
        }
        await tx.CommitAsync(ct);
        return StoreResult<PublishCustomerPolicyResultDto>.Success(new(
            kind, version.Version, version.Content, version.ContentSha256,
            version.PublishedAtUtc, Unchanged: false, policy.ConcurrencyStamp.ToString()));
    }

    public async Task<StoreResult<CustomerPolicyDocumentDto>> UnpublishCustomerPolicyAsync(
        CustomerPolicyKind kind, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<CustomerPolicyDocumentDto>(StorePermissionNames.Manage, true, ct) is { } denied) return denied;
        if (await GuardTenantOnlyAsync<CustomerPolicyDocumentDto>(StorePermissionNames.Manage, ct) is { } tenantOnly) return tenantOnly;
        if (CurrentTenantId is not { } tenantId) return Fail<CustomerPolicyDocumentDto>("tenant.required", "A resolved tenant is required.", 400);
        if (!Enum.IsDefined(kind)) return Fail<CustomerPolicyDocumentDto>("store.validation", "Choose a valid policy.");
        if (await GuardTenantActiveAsync<CustomerPolicyDocumentDto>(tenantId, ct) is { } suspended) return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return Fail<CustomerPolicyDocumentDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<CustomerPolicyDocumentDto>(store) is { } closed) return closed;

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await TakeCustomerPolicyLockAsync(store.Id, kind, ct);
        var policy = await _db.CustomerPolicies.FirstOrDefaultAsync(x => x.StoreId == store.Id && x.Kind == kind, ct);
        if (policy?.CurrentVersionId is not { } withdrawnId)
        {
            await tx.RollbackAsync(ct);
            return Fail<CustomerPolicyDocumentDto>("store.policy_not_published",
                "This policy is not published, so there is nothing to unpublish.", 409);
        }
        // Predicated on this store/kind/policy: a corrupt pointer at
        // another kind's/store's version (F-4) must not leak that
        // version number into the audit reason — it records null.
        // Unpublish still succeeds and clears the corrupt pointer:
        // public reads already fail closed, and clearing is the repair.
        var withdrawnVersion = await _db.CustomerPolicyVersions.AsNoTracking()
            .Where(x => x.Id == withdrawnId && x.StoreId == store.Id
                && x.Kind == kind && x.PolicyId == policy.Id)
            .Select(x => (int?)x.Version).FirstOrDefaultAsync(ct);
        // Pointer cleared; history and order snapshots are retained.
        // In-flight checkout/table consent for the withdrawn terms refuses
        // at placement (orders.terms_changed) via the placement re-read.
        policy.CurrentVersionId = null;
        policy.ConcurrencyStamp = Guid.NewGuid();
        StageAudit(store, "store.customer_policy_unpublished",
            $"Kind: {kind}. Version: {withdrawnVersion}.");
        if (await TrySavePolicyAsync<CustomerPolicyDocumentDto>(ct) is { } conflict)
        {
            await tx.RollbackAsync(ct);
            return conflict;
        }
        await tx.CommitAsync(ct);
        return StoreResult<CustomerPolicyDocumentDto>.Success(await LoadDocumentAsync(store.Id, kind, ct));
    }

    public async Task<StoreResult<CustomerPolicyDocumentDto>> RestoreCustomerPolicyAsync(
        CustomerPolicyKind kind, RestoreCustomerPolicyRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<CustomerPolicyDocumentDto>(StorePermissionNames.Manage, true, ct) is { } denied) return denied;
        if (await GuardTenantOnlyAsync<CustomerPolicyDocumentDto>(StorePermissionNames.Manage, ct) is { } tenantOnly) return tenantOnly;
        if (CurrentTenantId is not { } tenantId) return Fail<CustomerPolicyDocumentDto>("tenant.required", "A resolved tenant is required.", 400);
        if (!Enum.IsDefined(kind) || request is null)
            return Fail<CustomerPolicyDocumentDto>("store.validation", "Choose a valid policy and version.");
        if (await GuardTenantActiveAsync<CustomerPolicyDocumentDto>(tenantId, ct) is { } suspended) return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return Fail<CustomerPolicyDocumentDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<CustomerPolicyDocumentDto>(store) is { } closed) return closed;

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await TakeCustomerPolicyLockAsync(store.Id, kind, ct);
        var policy = await _db.CustomerPolicies.FirstOrDefaultAsync(x => x.StoreId == store.Id && x.Kind == kind, ct);
        // PolicyId bound too (F-4): restore can only point at this
        // policy's own version, never a same-store/kind foreign row.
        var target = policy is null ? null : await _db.CustomerPolicyVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.StoreId == store.Id && x.Kind == kind
                && x.PolicyId == policy.Id && x.Version == request.Version, ct);
        if (policy is null || target is null)
        {
            await tx.RollbackAsync(ct);
            return Fail<CustomerPolicyDocumentDto>("store.policy_version_not_found",
                "That published version was not found.", 404);
        }
        if (policy.CurrentVersionId == target.Id)
        {
            // Already current: 200 no-op, no audit row, stamp unchanged.
            await tx.RollbackAsync(ct);
            return StoreResult<CustomerPolicyDocumentDto>.Success(await LoadDocumentAsync(store.Id, kind, ct));
        }
        policy.CurrentVersionId = target.Id;
        policy.ConcurrencyStamp = Guid.NewGuid();
        StageAudit(store, "store.customer_policy_restored", $"Kind: {kind}. Version: {target.Version}.");
        if (await TrySavePolicyAsync<CustomerPolicyDocumentDto>(ct) is { } conflict)
        {
            await tx.RollbackAsync(ct);
            return conflict;
        }
        await tx.CommitAsync(ct);
        return StoreResult<CustomerPolicyDocumentDto>.Success(await LoadDocumentAsync(store.Id, kind, ct));
    }

    public async Task<StoreResult<CustomerPolicyVersionDto>> GetCustomerPolicyVersionAsync(
        CustomerPolicyKind kind, int version, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<CustomerPolicyVersionDto>(StorePermissionNames.View, false, ct) is { } denied) return denied;
        if (await GuardTenantOnlyAsync<CustomerPolicyVersionDto>(StorePermissionNames.View, ct) is { } tenantOnly) return tenantOnly;
        if (CurrentTenantId is not { } tenantId) return Fail<CustomerPolicyVersionDto>("tenant.required", "A resolved tenant is required.", 400);
        if (!Enum.IsDefined(kind)) return Fail<CustomerPolicyVersionDto>("store.validation", "Choose a valid policy.");
        if (await GuardTenantActiveAsync<CustomerPolicyVersionDto>(tenantId, ct) is { } suspended) return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return Fail<CustomerPolicyVersionDto>("store.not_found", "This tenant has no store yet.", 404);
        var row = await _db.CustomerPolicyVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.StoreId == store.Id && x.Kind == kind && x.Version == version, ct);
        if (row is null)
            return Fail<CustomerPolicyVersionDto>("store.policy_version_not_found",
                "That published version was not found.", 404);
        var pointer = await _db.CustomerPolicies.AsNoTracking()
            .Where(x => x.StoreId == store.Id && x.Kind == kind)
            .Select(x => new { x.Id, x.CurrentVersionId }).FirstOrDefaultAsync(ct);
        return StoreResult<CustomerPolicyVersionDto>.Success(new(
            kind, row.Version, row.Content, row.ContentSha256, row.PublishedAtUtc,
            // Current only when the pointer names this row AND this row
            // belongs to that policy (corrupt-pointer fail-closed, F-4).
            IsCurrent: pointer is not null && pointer.CurrentVersionId == row.Id
                && row.PolicyId == pointer.Id));
    }

    // -----------------------------------------------------------------------

    private async Task<CustomerPolicyDocumentDto> LoadDocumentAsync(
        Guid storeId, CustomerPolicyKind kind, CancellationToken ct)
    {
        var policies = await _db.CustomerPolicies.AsNoTracking()
            .Where(x => x.StoreId == storeId && x.Kind == kind).ToListAsync(ct);
        var versions = await _db.CustomerPolicyVersions.AsNoTracking()
            .Where(x => x.StoreId == storeId && x.Kind == kind)
            .OrderByDescending(x => x.Version).ToListAsync(ct);
        return Document(kind, policies, versions);
    }

    private static CustomerPolicyDocumentDto Document(
        CustomerPolicyKind kind,
        IReadOnlyList<StoreCustomerPolicy> policies,
        IReadOnlyList<StoreCustomerPolicyVersion> versions)
    {
        var row = policies.FirstOrDefault(x => x.Kind == kind);
        var history = versions.Where(x => x.Kind == kind)
            .OrderByDescending(x => x.Version).ToArray();
        // Id match alone is not enough (F-4): the pointed version must
        // belong to this policy/store — history is kind-filtered above
        // and store-filtered by callers, and this keeps the invariant
        // local even if a caller widens its load. Corrupt pointer =>
        // published null (fail closed), matching public reads.
        var current = row is null ? null : history.FirstOrDefault(x =>
            x.Id == row.CurrentVersionId && x.StoreId == row.StoreId && x.PolicyId == row.Id);
        var draft = row?.DraftContent;
        var hasDraftChanges = current is null
            ? !string.IsNullOrEmpty(draft)
            : !string.Equals(draft ?? string.Empty, current.Content, StringComparison.Ordinal);
        return new CustomerPolicyDocumentDto(
            kind, draft, row?.DraftUpdatedAtUtc,
            current is null ? null : new CustomerPolicyPublishedDto(
                current.Version, current.Content, current.ContentSha256, current.PublishedAtUtc),
            (row?.ConcurrencyStamp ?? Guid.Empty).ToString(),
            hasDraftChanges,
            history.Select(x => new CustomerPolicyHistoryEntryDto(
                x.Version, x.ContentSha256, x.PublishedAtUtc,
                current is not null && x.Id == current.Id)).ToArray());
    }

    /// <summary>True when the caller supplied an expected stamp that does
    /// not match the row's current stamp (all-zero Guid = no row yet).
    /// An absent/blank expected stamp means no check — deliberate F-5
    /// last-write-wins for legacy clients (see class doc).</summary>
    private static bool StampMismatch(StoreCustomerPolicy? row, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected)) return false;
        return !Guid.TryParse(expected, out var stamp)
            || stamp != (row?.ConcurrencyStamp ?? Guid.Empty);
    }

    private static bool IsBidiOrZeroWidth(char c)
        => c is >= '\u202A' and <= '\u202E'      // bidi embeddings/overrides
            or >= '\u2066' and <= '\u2069'       // bidi isolates
            or >= '\u200B' and <= '\u200F'       // zero-width + directional marks
            or '\u061C'                           // Arabic letter mark (bidi)
            or '\u2060'                           // word joiner (invisible)
            or '\u00AD'                           // soft hyphen (invisible unless broken)
            or '\uFEFF';                          // BOM / zero-width no-break space

    /// <summary>Unfilled starter prompt: a "[...]" bracket pair or a
    /// "{{...}}" template marker anywhere in the text.</summary>
    private static bool ContainsPlaceholder(string content)
    {
        if (content.Contains("{{", StringComparison.Ordinal)
            || content.Contains("}}", StringComparison.Ordinal))
            return true;
        var open = content.IndexOf('[');
        return open >= 0 && content.IndexOf(']', open + 1) > open;
    }

    /// <summary>Per-store/kind advisory lock (PostgreSQL only; the SQLite
    /// test harness arbitrates via the concurrency token + unique
    /// indexes). Order placement takes the OrderingTerms key inside its
    /// creation transaction before re-reading consent, so a publish/
    /// unpublish/restore can never commit between that re-read and the
    /// order insert. Callers must already hold a transaction.</summary>
    private async Task TakeCustomerPolicyLockAsync(Guid storeId, CustomerPolicyKind kind, CancellationToken ct)
    {
        if (!string.Equals(_db.Database.ProviderName, NpgsqlProviderName, StringComparison.Ordinal))
            return;
        var lockKey = CustomerPolicyLockKeys.ForStore(storeId, kind);
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
    }

    /// <summary>Saves, mapping every lost-race shape (concurrency token,
    /// unique index, SQLite writer lock in the test harness) to the one
    /// 409 store.policy_conflict — a concurrent publish/first-draft is a
    /// caller conflict, never a 500. Other database failures surface.</summary>
    private async Task<StoreResult<T>?> TrySavePolicyAsync<T>(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail<T>(PolicyConflictCode, PolicyConflictMessage, 409);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex) || IsSqliteWriterRace(ex))
        {
            _db.ChangeTracker.Clear();
            return Fail<T>(PolicyConflictCode, PolicyConflictMessage, 409);
        }
    }

    private static bool IsSqliteWriterRace(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current.GetType().FullName != "Microsoft.Data.Sqlite.SqliteException") continue;
            if (current.Message.Contains("UNIQUE constraint", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private async Task<StoreResult<T>> RollbackPolicyAsync<T>(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, CancellationToken ct)
    {
        await tx.RollbackAsync(ct);
        _db.ChangeTracker.Clear();
        return Fail<T>(PolicyConflictCode, PolicyConflictMessage, 409);
    }
}
