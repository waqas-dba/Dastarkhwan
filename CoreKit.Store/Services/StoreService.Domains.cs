using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Custom domains (completion program, A5b): the store's own public
/// hostnames, registered and proven by DNS TXT, promoted to primary by
/// an explicit act. Domain is a Store CAPABILITY, not a module: the
/// rows live beside the store. Clean-address rule (2027-01-02): ONE
/// address for the whole business — the free canonical address is
/// /{slug} (pages /{slug}/menu|checkout|contact|order/{number}|…),
/// the custom-domain canonical is the host root (/, /menu, … — the
/// slug/business name is never repeated in the path), old /s/{slug}/…
/// page links 301 to the same clean page, branch links 301 to the
/// tenant address (branch is chosen inside), and a former main
/// address 301-redirects to the current main address. The serving
/// layer (SharePreviewMiddleware) applies those redirects; this
/// service owns the domain state they read. Writes are OWNER-only
/// (fresh owner check on top of fresh store.manage); reads stay
/// store.view tenant-only.
///
/// Discipline, mirroring the module's standing rules:
///  - Every operation resolves strictly inside the caller's own store:
///    a domain id from another store or tenant is indistinguishable
///    from a missing one (store.not_found, STR-SEC-002).
///  - Reads need store.view; writes need FRESH store.manage (the D-030
///    service re-check, on top of the endpoint's own requirement).
///  - The host is normalized by StoreDomainHostRules (the one funnel
///    registration and resolution share) and is GLOBALLY unique —
///    checked across tenants by design (the slug-namespace precedent)
///    with UNIQUE(Host) as the race backstop.
///  - The verification token follows the QR doctrine (TableQrToken):
///    256-bit CSPRNG, SHA-256 hash stored, raw value disclosed exactly
///    once in the registration response. Verification hashes each TXT
///    string DNS returns and compares hashes — the raw token never
///    needs to be stored or re-read, and a TXT record that merely
///    CONTAINS the token among other text does not verify (exact match
///    only, so a proof cannot be smuggled into an unrelated record).
///  - Verify distinguishes "DNS answered, proof absent"
///    (store.domain_not_verified 409, state unchanged) from "DNS could
///    not be asked" (store.domain_dns_unreachable 502, state
///    unchanged): a resolver outage must never read as a failed proof.
///  - Q-08 (L4-07): ownership is RE-proven over time. Verify on a
///    Verified/Active domain re-checks DNS (no longer idempotent
///    success); List re-checks due/failed domains (bounded, ≤5);
///    SetPrimary re-checks when due/failed. Proof absent stamps
///    OwnershipCheckFailedSinceUtc and starts the 7-day grace
///    (serving continues, owner warned via the DTO); past grace an
///    Active primary demotes to Verified/not-primary and the
///    resolver refuses it even before demotion lands. DNS
///    unreachable changes nothing. Re-proving clears the failure.
///  - SetPrimary is the Verified → Active transition: it promotes the
///    domain and demotes the previous primary to Verified in the same
///    save (the partial unique index makes a second primary
///    structurally impossible). Deleting the primary promotes nobody —
///    the store falls back to its slug URL until the owner promotes
///    another domain (no silent canonical change).
/// </summary>
public sealed partial class StoreService
{
    /// <summary>The DNS name the TXT proof is published under.</summary>
    internal static string VerificationRecordName(string host) => $"_dastarkhwan.{host}";

    // C-A03 abuse bounds (D-150): at most 5 domains per store; a Pending
    // registration expires after 7 days and releases the hostname.
    internal const int MaxDomainsPerStore = 5;
    internal static readonly TimeSpan PendingDomainTtl = TimeSpan.FromDays(7);
    private DateTime PendingCutoff => UtcNow - PendingDomainTtl;
    private bool IsPendingExpired(StoreDomain row)
        => row.Status == StoreDomainStatus.Pending && row.CreatedAtUtc <= PendingCutoff;
    // Review R3 (M-3): prune is scoped to the CALLER'S OWN store only.
    // The former null-store variant deleted every tenant's expired
    // pending domains inside a tenant request — a cross-tenant write
    // that RLS would refuse post-activation, breaking domain creation.
    // Other tenants' expired rows are pruned by their own requests (and
    // host uniqueness still arbitrates re-registration races).
    private async Task PruneExpiredPendingDomainsAsync(Guid storeId, CancellationToken ct)
    {
        var cutoff = PendingCutoff;
        var expired = await _db.StoreDomains
            .Where(x => x.StoreId == storeId
                && x.Status == StoreDomainStatus.Pending && x.CreatedAtUtc <= cutoff)
            .ToListAsync(ct);
        if (expired.Count == 0) return;
        _db.StoreDomains.RemoveRange(expired);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Per-store advisory lock serializing domain creation so the
    /// cap-5 count-then-insert cannot race (M-3). Caller holds a
    /// transaction; non-PostgreSQL providers skip (unique host index
    /// still arbitrates).</summary>
    private async Task TakeDomainLockAsync(Guid storeId, CancellationToken ct)
    {
        if (_db.Database.ProviderName != NpgsqlProviderName) return;
        var lockKey = $"store:domains:{storeId:N}";
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
    }
    private async Task<bool> HasCustomDomainEntitlementAsync(Guid tenantId, CancellationToken ct)
        => await _entitlements.HasFeatureAsync(tenantId, StoreFeatureKeys.CustomDomain, ct);

    /// <summary>Owner-only domain writes (2027-01-02): the web address
    /// is the whole business's address, so only the owner changes it —
    /// a tenant manager holding store.manage is refused, a branch role
    /// never reaches here (store.manage is tenant-only). Fresh check:
    /// a revoked owner loses the write at once. System calls and a
    /// hand-built service without the access port keep the
    /// store.manage guard alone (the branchGuard precedent).</summary>
    private async Task<StoreResult<T>?> GuardDomainOwnerAsync<T>(Guid tenantId, CancellationToken ct)
    {
        if (IsSystemCall || _access is null) return null;
        if (ActorId is not { } actorId)
            return Fail<T>(ForbiddenCode, "The web address is owner-only. Ask the owner.", 403);
        CoreKit.Access.Contracts.EffectiveAccess access;
        try
        {
            access = await _access.GetFreshAccessAsync(
                actorId, CoreKit.Access.Contracts.AccessScope.ForTenant(tenantId), ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Fail closed: an unreadable membership never writes domains.
            return Fail<T>(ForbiddenCode, "The web address is owner-only. Ask the owner.", 403);
        }
        return access.IsMember && access.IsOwner
            ? null
            : Fail<T>(ForbiddenCode, "The web address is owner-only. Ask the owner.", 403);
    }
    private static bool IsPlatformHost(string host)
    {
        // Static denylist; deployment platform hosts are additionally refused
        // at the Web/Integration layer via Platform:Hosts config (D-150).
        return host is "localhost" or "dastarkhwan.pk" or "www.dastarkhwan.pk"
            || host.EndsWith(".dastarkhwan.pk", StringComparison.Ordinal);
    }

    public async Task<StoreResult<IReadOnlyList<StoreDomainDto>>> ListDomainsAsync(CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<IReadOnlyList<StoreDomainDto>>(StorePermissionNames.View, fresh: false, ct);
        if (preambleFailure is not null) return preambleFailure;
        if (await GuardTenantOnlyAsync<IReadOnlyList<StoreDomainDto>>(StorePermissionNames.View, ct) is { } tenantOnly) return tenantOnly;
        var (store, storeFailure) = await StoreStoreAsync<IReadOnlyList<StoreDomainDto>>(tenantId, ct);
        if (storeFailure is not null) return storeFailure;
        await PruneExpiredPendingDomainsAsync(store!.Id, ct);
        var rows = await _db.StoreDomains
            .Where(x => x.StoreId == store!.Id)
            .OrderByDescending(x => x.IsPrimary).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        // Q-08 triggered revalidation: the owner's own list is a
        // check point (≤5 domains, DNS only when due or a failure
        // stands). Unreachable DNS leaves state untouched.
        var rechecked = false;
        foreach (var row in rows.Where(r => r.Status is StoreDomainStatus.Verified or StoreDomainStatus.Active
                     && (r.OwnershipCheckFailedSinceUtc is not null
                         || StoreDomainRevalidation.IsDue(r.LastOwnershipCheckAtUtc, r.VerifiedAtUtc, UtcNow))))
        {
            if (await ApplyOwnershipCheckAsync(store!, row, ct) != OwnershipCheck.Unreachable)
                rechecked = true;
        }
        if (rechecked) await _db.SaveChangesAsync(ct);
        var serving = await ServingContextAsync(tenantId, store!, ct);
        return StoreResult<IReadOnlyList<StoreDomainDto>>.Success(
            rows.Select(row => ToDomainDto(row, serving)).ToArray());
    }

    public async Task<StoreResult<CreateStoreDomainResult>> CreateDomainAsync(
        CreateStoreDomainRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<CreateStoreDomainResult>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        if (await GuardDomainOwnerAsync<CreateStoreDomainResult>(tenantId, ct) is { } notOwner) return notOwner;
        if (request is null) return Fail<CreateStoreDomainResult>("store.validation", "Domain details are required.");
        var (store, storeFailure) = await StoreStoreAsync<CreateStoreDomainResult>(tenantId, ct);
        if (storeFailure is not null) return storeFailure;

        if (await FirstValidationErrorAsync(_createDomainValidator, request, ct) is { } validation)
            return Fail<CreateStoreDomainResult>("store.validation", validation);
        var host = StoreDomainHostRules.TryNormalize(request.Host, out var normalized) ? normalized : null;
        if (host is null) return Fail<CreateStoreDomainResult>("store.validation", "The domain is not a valid hostname.");
        if (store!.Status == StoreStatus.Closed)
            return Fail<CreateStoreDomainResult>("store.invalid_transition", "The store is Closed; domains can no longer be added.", 409);
        if (IsPlatformHost(host))
            return Fail<CreateStoreDomainResult>("store.domain_reserved", "That domain is reserved for the platform.", 409);
        if (!await HasCustomDomainEntitlementAsync(tenantId, ct))
            return Fail<CreateStoreDomainResult>("store.domain_not_entitled", "Your plan does not include a custom domain. Choose a plan with custom domain under Plan & bills.", 403);
        await PruneExpiredPendingDomainsAsync(store.Id, ct);
        // M-3: cap check + insert under the per-store advisory lock in
        // one transaction, so concurrent creates cannot exceed the cap.
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await TakeDomainLockAsync(store.Id, ct);
                if (await _db.StoreDomains.CountAsync(x => x.StoreId == store.Id, ct) >= MaxDomainsPerStore)
                    return Fail<CreateStoreDomainResult>("store.domain_limit", $"A store may have at most {MaxDomainsPerStore} custom domains. Delete one first.", 409);

                // Global uniqueness (the slug-namespace precedent): another
                // tenant's domain blocks registration exactly like this store's
                // own duplicate — one answer, store.domain_taken, either way.
                if (await _db.StoreDomains.AsPlatformAdmin().AnyAsync(x => x.Host == host, ct))
                    return Fail<CreateStoreDomainResult>("store.domain_taken",
                        "That domain is already registered to a store.", 409);

                var rawToken = TableQrToken.Generate();
                var row = new StoreDomain
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store!.Id, Host = host,
                    VerificationTokenHash = TableQrToken.Hash(rawToken),
                    Status = StoreDomainStatus.Pending, IsPrimary = false,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                };
                _db.StoreDomains.Add(row);
                StageAudit(store, "store.domain_created", $"Domain '{host}' registered.");
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger?.LogInformation("Custom domain {Host} registered for store {StoreId} of tenant {TenantId}.",
                    host, store.Id, tenantId);
                var serving = await ServingContextAsync(tenantId, store, ct);
                return StoreResult<CreateStoreDomainResult>.Success(new CreateStoreDomainResult(
                    ToDomainDto(row, serving),
                    new StoreDomainVerificationDto("TXT", VerificationRecordName(host), rawToken)));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<CreateStoreDomainResult>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A registration that raced past the check lost to UNIQUE(Host).
            _db.ChangeTracker.Clear();
            return Fail<CreateStoreDomainResult>("store.domain_taken",
                "That domain is already registered to a store.", 409);
        }
    }

    public async Task<StoreResult<StoreDomainDto>> VerifyDomainAsync(Guid domainId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreDomainDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        if (await GuardDomainOwnerAsync<StoreDomainDto>(tenantId, ct) is { } notOwner) return notOwner;
        var (store, storeFailure) = await StoreStoreAsync<StoreDomainDto>(tenantId, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await DomainRowAsync(store!, domainId, ct);
        if (row is null) return DomainNotFound();

        if (store!.Status == StoreStatus.Closed)
            return Fail<StoreDomainDto>("store.invalid_transition", "The store is Closed; domains can no longer be changed.", 409);
        if (IsPendingExpired(row))
        {
            _db.StoreDomains.Remove(row);
            await _db.SaveChangesAsync(ct);
            return Fail<StoreDomainDto>("store.domain_expired", "This domain registration expired. Register it again to get a new verification record.", 409);
        }
        if (row.Status == StoreDomainStatus.Pending && !await HasCustomDomainEntitlementAsync(tenantId, ct))
            return Fail<StoreDomainDto>("store.domain_not_entitled", "Your plan does not include a custom domain.", 403);

        // Q-08 (L4-07): EVERY verify asks DNS — including Verified/
        // Active, which formerly answered idempotent success with no
        // round-trip (ownership proven once, never re-validated).
        var check = await CheckOwnershipAsync(row, ct);
        if (check == OwnershipCheck.Unreachable)
            return Fail<StoreDomainDto>("store.domain_dns_unreachable",
                "The domain's DNS records could not be checked right now; try again later.", 502);
        if (check == OwnershipCheck.Absent)
        {
            if (row.Status == StoreDomainStatus.Pending)
                return Fail<StoreDomainDto>("store.domain_not_verified",
                    "The verification TXT record was not found yet; DNS changes can take a while to propagate.", 409);
            // Proven before, absent now: stamp the failure (grace
            // starts), demote past grace, and say it plainly.
            await ApplyOwnershipCheckAsync(store!, row, ct, check);
            await _db.SaveChangesAsync(ct);
            var lapsed = StoreDomainRevalidation.IsLapsed(row.OwnershipCheckFailedSinceUtc, UtcNow);
            return Fail<StoreDomainDto>(
                lapsed ? "store.domain_ownership_lapsed" : "store.domain_ownership_at_risk",
                lapsed
                    ? "We can no longer find the proof line for this address, so it has stopped opening your shop. Add the proof line again where you bought the address, then press Check now."
                    : "We can no longer find the proof line for this address. It will keep opening your shop for a few days — add the proof line again where you bought the address, then press Check now.",
                409);
        }

        var firstProof = row.Status == StoreDomainStatus.Pending;
        if (firstProof)
        {
            row.Status = StoreDomainStatus.Verified;
            row.VerifiedAtUtc = UtcNow;
        }
        await ApplyOwnershipCheckAsync(store!, row, ct, check);
        Touch(row);
        if (firstProof)
            StageAudit(store!, "store.domain_verified", $"Domain '{row.Host}' verified.");
        if (await TrySaveAsync<StoreDomainDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Custom domain {Host} ownership proven for store {StoreId} of tenant {TenantId}.",
            row.Host, store!.Id, tenantId);
        return StoreResult<StoreDomainDto>.Success(
            ToDomainDto(row, await ServingContextAsync(tenantId, store, ct)));
    }

    private enum OwnershipCheck { Proven, Absent, Unreachable }

    /// <summary>One DNS ownership probe: hash comparison, exact
    /// match only (the registration doctrine). Unreachable (no
    /// resolver wired, DNS transport failure) is NOT absent — an
    /// outage must never start the lapse clock.</summary>
    private async Task<OwnershipCheck> CheckOwnershipAsync(StoreDomain row, CancellationToken ct)
    {
        if (_txtResolver is null) return OwnershipCheck.Unreachable;
        IReadOnlyList<string> records;
        try
        {
            records = await _txtResolver.GetTxtRecordsAsync(VerificationRecordName(row.Host), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning("DNS TXT lookup failed for domain {DomainId} (host {Host}): {Error}",
                row.Id, row.Host, ex.GetType().Name);
            return OwnershipCheck.Unreachable;
        }
        return records.Any(record => TableQrToken.Hash(record.Trim()) == row.VerificationTokenHash)
            ? OwnershipCheck.Proven
            : OwnershipCheck.Absent;
    }

    /// <summary>Applies a probe verdict to the row (caller saves):
    /// proven stamps the check and clears any failure; absent stamps
    /// the failure start once and, past the grace window, demotes an
    /// Active primary to Verified/not-primary with an audit row so
    /// serving stops. Returns the verdict for caller branching.</summary>
    private async Task<OwnershipCheck> ApplyOwnershipCheckAsync(
        Domain.Store store, StoreDomain row, CancellationToken ct, OwnershipCheck? known = null)
    {
        var check = known ?? await CheckOwnershipAsync(row, ct);
        if (check == OwnershipCheck.Proven)
        {
            row.LastOwnershipCheckAtUtc = UtcNow;
            row.OwnershipCheckFailedSinceUtc = null;
            Touch(row);
        }
        else if (check == OwnershipCheck.Absent)
        {
            row.OwnershipCheckFailedSinceUtc ??= UtcNow;
            if (StoreDomainRevalidation.IsLapsed(row.OwnershipCheckFailedSinceUtc, UtcNow)
                && row.Status == StoreDomainStatus.Active)
            {
                row.Status = StoreDomainStatus.Verified;
                row.IsPrimary = false;
                StageAudit(store, "store.domain_ownership_lapsed",
                    $"Domain '{row.Host}' stopped serving: ownership proof absent past the grace window.");
            }
            Touch(row);
        }
        return check;
    }

    public async Task<StoreResult<StoreDomainDto>> SetPrimaryDomainAsync(Guid domainId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreDomainDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        if (await GuardDomainOwnerAsync<StoreDomainDto>(tenantId, ct) is { } notOwner) return notOwner;
        var (store, storeFailure) = await StoreStoreAsync<StoreDomainDto>(tenantId, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await DomainRowAsync(store!, domainId, ct);
        if (row is null) return DomainNotFound();

        if (store!.Status == StoreStatus.Closed)
            return Fail<StoreDomainDto>("store.invalid_transition", "The store is Closed; domains can no longer be changed.", 409);
        if (!await HasCustomDomainEntitlementAsync(tenantId, ct))
            return Fail<StoreDomainDto>("store.domain_not_entitled", "Your plan does not include a custom domain.", 403);
        if (row.Status == StoreDomainStatus.Pending)
            return Fail<StoreDomainDto>("store.invalid_transition",
                "Verify the domain before making it primary.", 409);
        // Q-08: promotion re-proves ownership when the last check is
        // due or a failure stands — a lapsed domain cannot be made
        // (or kept) primary on an old proof.
        if (row.OwnershipCheckFailedSinceUtc is not null
            || StoreDomainRevalidation.IsDue(row.LastOwnershipCheckAtUtc, row.VerifiedAtUtc, UtcNow))
        {
            var check = await ApplyOwnershipCheckAsync(store!, row, ct);
            if (check == OwnershipCheck.Unreachable)
                return Fail<StoreDomainDto>("store.domain_dns_unreachable",
                    "The domain's DNS records could not be checked right now; try again later.", 502);
            await _db.SaveChangesAsync(ct);
            if (check == OwnershipCheck.Absent)
                return Fail<StoreDomainDto>("store.domain_ownership_at_risk",
                    "We can no longer find the proof line for this address, so it cannot be your main address. Add the proof line again where you bought the address, then press Check now.",
                    409);
        }
        if (row.IsPrimary && row.Status == StoreDomainStatus.Active)
            return StoreResult<StoreDomainDto>.Success(
                ToDomainDto(row, await ServingContextAsync(tenantId, store, ct))); // no change

        // Demote-then-promote as TWO saves inside one transaction (the
        // SetMainBranchAsync pattern): the partial unique index on
        // (StoreId) WHERE IsPrimary is checked per statement, so a
        // single save carrying both flips can violate it mid-flight.
        // The outgoing primary falls back to Verified (still proven —
        // resolution honours Active only, so it stops resolving when
        // this transaction commits).
        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                var current = await _db.StoreDomains
                    .FirstOrDefaultAsync(x => x.StoreId == store!.Id && x.IsPrimary && x.Id != row.Id, ct);
                if (current is not null)
                {
                    current.IsPrimary = false;
                    current.Status = StoreDomainStatus.Verified;
                    // Old address (2027-01-02): the outgoing main
                    // address keeps sending customers to the new main
                    // address (301) instead of going dark — the stamp
                    // is what tells it apart from a proved-but-never-
                    // main address, which does not open at all.
                    current.FormerPrimaryAtUtc = UtcNow;
                    Touch(current);
                    await _db.SaveChangesAsync(ct);
                }
                row.IsPrimary = true;
                row.Status = StoreDomainStatus.Active;
                row.FormerPrimaryAtUtc = null; // main again, not an old address
                Touch(row);
                StageAudit(store!, "store.domain_primary_set", $"Domain '{row.Host}' set as primary.");
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return StoreResult<StoreDomainDto>.Success(
                    ToDomainDto(row, await ServingContextAsync(tenantId, store, ct)));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreDomainDto>();
        }
    }

    public async Task<StoreResult<StoreDomainDto>> DeleteDomainAsync(Guid domainId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreDomainDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        if (await GuardDomainOwnerAsync<StoreDomainDto>(tenantId, ct) is { } notOwner) return notOwner;
        var (store, storeFailure) = await StoreStoreAsync<StoreDomainDto>(tenantId, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await DomainRowAsync(store!, domainId, ct);
        if (row is null) return DomainNotFound();

        var dto = ToDomainDto(row, await ServingContextAsync(tenantId, store!, ct));
        _db.StoreDomains.Remove(row);
        // Deleting the primary promotes nobody (see the class comment):
        // the audit row is the record of the canonical change.
        StageAudit(store!, "store.domain_deleted", $"Domain '{row.Host}' deleted.");
        if (await TrySaveAsync<StoreDomainDto>(ct) is { } conflict) return conflict;
        return StoreResult<StoreDomainDto>.Success(dto);
    }

    // Store resolution for the domain surface: like BranchStoreAsync but
    // WITHOUT the Closed-store freeze for list/delete only: a Closed
    // store's owner must be able to release/inspect hostnames. Create,
    // verify and set-primary apply their own Closed freeze (C-A06).

    private async Task<(Domain.Store? Row, StoreResult<T>? Failure)> StoreStoreAsync<T>(
        Guid tenantId, CancellationToken ct)
    {
        var store = await CurrentStoreRowAsync(tenantId, ct);
        return store is null
            ? (null, Fail<T>("store.not_found", "This tenant has no store yet.", 404))
            : (store, null);
    }

    /// <summary>Store-scoped domain resolution (STR-SEC-002): by
    /// (StoreId, DomainId) with StoreId from the caller's own store — a
    /// foreign domain answers exactly like a missing one.</summary>
    private Task<StoreDomain?> DomainRowAsync(Domain.Store store, Guid domainId, CancellationToken ct)
        => _db.StoreDomains.FirstOrDefaultAsync(x => x.Id == domainId && x.StoreId == store.Id, ct);

    private static StoreResult<StoreDomainDto> DomainNotFound()
        => Fail<StoreDomainDto>("store.not_found", "Domain was not found.", 404);

    private void Touch(StoreDomain row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    /// <summary>Serving legs shared by every domain DTO (C-2/H-4): the
    /// same truth StoreResolver.ResolveSlugByHostAsync applies, evaluated
    /// once per request. Fail-closed like the resolver: an unwired tenant
    /// checker or entitlement reader means not serving.</summary>
    // Entitled is tri-state (Phase 0): null = plan unreadable, which
    // must never be reported to the owner as "not in your plan".
    private sealed record ServingContext(bool? Entitled, bool TenantActive,
        StoreStatus StoreStatus, bool StoreIsPublic);

    private async Task<ServingContext> ServingContextAsync(
        Guid tenantId, Domain.Store store, CancellationToken ct)
    {
        var entitled = await _entitlements.HasFeatureStateAsync(
            tenantId, StoreFeatureKeys.CustomDomain, ct);
        var tenantActive = false;
        if (_tenantStatus is not null)
        {
            try { tenantActive = await _tenantStatus.IsActiveAsync(tenantId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { tenantActive = false; }
        }
        return new ServingContext(entitled, tenantActive, store.Status, store.IsPublic);
    }

    private StoreDomainDto ToDomainDto(StoreDomain row, ServingContext serving)
    {
        string? reason =
            row.Status == StoreDomainStatus.Pending ? "pending_verification"
            : StoreDomainRevalidation.IsLapsed(row.OwnershipCheckFailedSinceUtc, UtcNow) ? "ownership_lapsed"
            : row.Status != StoreDomainStatus.Active || !row.IsPrimary ? "not_primary"
            : serving.StoreStatus != StoreStatus.Active ? "store_not_active"
            : !serving.StoreIsPublic ? "store_not_public"
            : !serving.TenantActive ? "tenant_not_active"
            : serving.Entitled is null ? "plan_unreadable"
            : serving.Entitled == false ? "not_entitled"
            : null;
        return new StoreDomainDto(
            row.Id, row.Host, row.Status, row.IsPrimary, row.CreatedAtUtc, row.VerifiedAtUtc,
            row.Status == StoreDomainStatus.Pending ? row.CreatedAtUtc + PendingDomainTtl : null,
            IsServing: reason is null, NotServingReason: reason,
            LastOwnershipCheckAtUtc: row.LastOwnershipCheckAtUtc,
            OwnershipCheckFailedSinceUtc: row.OwnershipCheckFailedSinceUtc,
            FormerPrimaryAtUtc: row.FormerPrimaryAtUtc);
    }
}
