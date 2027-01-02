using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Branch operations (ST-03), split from StoreService following Subscription's
/// partial-class pattern so the store-profile surface does not grow into a
/// monolith. Every operation shares the module's disciplines: the D-030
/// service-layer guards (fresh permission on writes), the T-3 suspended-tenant
/// check, store-scoped branch resolution (a branch id from another store or
/// tenant is indistinguishable from a missing one — STR-SEC-002), one staged
/// audit row per mutation, and the concurrency-token → 409 mapping on every save.
/// </summary>
public sealed partial class StoreService
{
    // ---------------------------------------------------------------------------
    // Shared preamble: permission guard → resolved tenant → tenant Active (T-3).
    // Store resolution then distinguishes "no store" (404) and, for writes, a
    // Closed store (frozen: its branches are history and can no longer change).
    // Reads of a Closed store stay available, mirroring the store surface itself.
    // ---------------------------------------------------------------------------

    private async Task<(Guid TenantId, StoreResult<T>? Failure)> BranchPreambleAsync<T>(
        string permission, bool fresh, CancellationToken ct)
    {
        if (await GuardTenantAsync<T>(permission, fresh, ct) is { } denied) return (Guid.Empty, denied);
        if (CurrentTenantId is not { } tenantId)
            return (Guid.Empty, Fail<T>("tenant.required", "A resolved tenant is required.", 400));
        if (await GuardTenantActiveAsync<T>(tenantId, ct) is { } suspended) return (Guid.Empty, suspended);
        return (tenantId, null);
    }

    /// <summary>Any-of preamble (D-146A): same discipline as
    /// <see cref="BranchPreambleAsync{T}"/>, authorized by any one of the
    /// named permissions (the table surface: tables.* or store.*).</summary>
    private async Task<(Guid TenantId, StoreResult<T>? Failure)> BranchPreambleAnyAsync<T>(
        bool fresh, CancellationToken ct, params string[] permissions)
    {
        if (await GuardTenantAnyAsync<T>(fresh, ct, permissions) is { } denied) return (Guid.Empty, denied);
        if (CurrentTenantId is not { } tenantId)
            return (Guid.Empty, Fail<T>("tenant.required", "A resolved tenant is required.", 400));
        if (await GuardTenantActiveAsync<T>(tenantId, ct) is { } suspended) return (Guid.Empty, suspended);
        return (tenantId, null);
    }

    private async Task<(Domain.Store? Row, StoreResult<T>? Failure)> BranchStoreAsync<T>(
        Guid tenantId, bool forWrite, CancellationToken ct)
    {
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null) return (null, Fail<T>("store.not_found", "This tenant has no store yet.", 404));
        if (forWrite && store.Status == StoreStatus.Closed)
            return (null, Fail<T>("store.invalid_transition",
                "The store is Closed; its branches can no longer be changed.", 409));
        return (store, null);
    }

    /// <summary>Store-scoped branch resolution (STR-SEC-002): the branch is loaded
    /// by (StoreId, BranchId) with StoreId taken from the caller's own store —
    /// never by branch id alone — so a foreign branch answers exactly like a
    /// missing one.</summary>
    private Task<StoreBranch?> BranchRowAsync(Domain.Store store, Guid branchId, CancellationToken ct)
        => _db.Branches.FirstOrDefaultAsync(x => x.Id == branchId && x.StoreId == store.Id, ct);

    private static StoreResult<T> BranchNotFound<T>()
        => Fail<T>("store.not_found", "Branch was not found.", 404);

    /// <summary>The per-store advisory lock serializing every operation that changes
    /// the branch count or the Main landscape (create, SetMain, suspend/close of a
    /// branch). Callers must already hold a transaction; on non-PostgreSQL
    /// providers the call is skipped and the unique indexes arbitrate (the
    /// CreateStoreAsync precedent).</summary>
    private async Task TakeBranchLockAsync(Guid storeId, CancellationToken ct)
    {
        if (_db.Database.ProviderName != NpgsqlProviderName) return;
        var lockKey = $"store:branches:{storeId:N}";
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
    }

    // ---------------------------------------------------------------------------
    // Creation — permission AND entitlement (D-048 fencing). The entitlement limit
    // is resolved through the ST-02 gate INSIDE the per-store advisory lock,
    // immediately before the count check (VER-STORE-001): resolving it before
    // queueing let every create waiting on the lock serialize against a limit
    // captured before a downgrade committed, admitting branches up to the OLD
    // limit. Inside the lock each create revalidates against the limit current
    // when its turn comes — the gate's generation-keyed cache (D-101) makes a
    // committed same-instance downgrade visible to that resolution. The reader
    // still runs on Subscription's own DbContext and cannot join this
    // transaction (STR-NFR-006), so limit+count are not one atomic snapshot
    // against the downgrade writer itself: a downgrade committing after the
    // lock holder resolved its limit can admit that ONE in-flight create under
    // the previous limit (it linearizes before the downgrade); every queued
    // create behind it revalidates. Closing even that window requires the
    // Subscription downgrade writer to take this same per-store lock, which is
    // outside Store's module boundary. UNIQUE(StoreId, Code) and the partial
    // Main index are the database backstops.
    // ---------------------------------------------------------------------------

    public async Task<StoreResult<StoreBranchDto>> CreateBranchAsync(CreateBranchRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreBranchDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<StoreBranchDto>("store.validation", "Branch details are required.");
        if (_tenantLookup is not null && !await _tenantLookup.ExistsAsync(tenantId, ct))
            return Fail<StoreBranchDto>("store.tenant_not_found", "Tenant was not found.", 404);
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;

        // Shape validation (FluentValidation Stage 4) at the position the former
        // inline checks ran, in the same order: CreateBranchRequestValidator lifts
        // the name, code-shape, contacts, address, location and timezone checks
        // verbatim. The cleaned values are then recomputed with the same helpers
        // (the validator has already proven they succeed). The reserved-code check
        // keeps its dedicated code and stays here, as do code uniqueness and the
        // branch-count entitlement below.
        if (await FirstValidationErrorAsync(_createBranchValidator, request, ct) is { } validation)
            return Fail<StoreBranchDto>("store.validation", validation);
        var name = CleanText(request.Name)!;
        // OB-11: an EXPLICIT code stays strict (validator-proven shape,
        // reserved refused); a DERIVED code never blocks creation — long
        // names truncate, short/non-Latin names fall back, reserved words
        // suffix, and a collision suffixes inside the lock below.
        var explicitCode = CleanText(request.Code);
        var code = explicitCode is not null
            ? NormalizeSlug(explicitCode)!
            : DeriveSlug(name, "branch");
        if (explicitCode is not null && ReservedSlugs.Contains(code))
            return Fail<StoreBranchDto>("store.branch_code_reserved",
                "That branch code is reserved for the platform and cannot be used for a branch.");
        var timezone = NormalizeBranchTimezone(request.Timezone)!;

        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await TakeBranchLockAsync(store!.Id, ct);

                // Entitlement revalidated INSIDE the lock (VER-STORE-001), on
                // every execution-strategy attempt: the limit that decides this
                // create is the one current when the lock was acquired, never
                // one captured while queueing behind other creates. A resolved
                // limit of zero is the gate's fail-closed answer for
                // unconfigured / mis-typed / unavailable — the plan grants no
                // branches at all, which is a different signal from a
                // configured limit that happens to be full (spec §D.11).
                var limit = await _entitlements.GetBranchLimitAsync(tenantId, ct);
                if (!limit.IsUnlimited && limit.Limit == 0)
                {
                    _logger?.LogWarning(
                        "Branch creation denied for tenant {TenantId} (store {StoreId}): the plan grants no branches (store.max_branches resolved to zero).",
                        tenantId, store.Id);
                    return Fail<StoreBranchDto>("store.branches_not_entitled",
                        "The tenant's plan does not include branches (store.max_branches is not configured).", 403);
                }

                // The STR-FR-009 counting rule: every non-Closed branch counts.
                var count = await _db.Branches.CountAsync(x => x.StoreId == store.Id && x.Status != StoreBranchStatus.Closed, ct);
                if (!limit.IsUnlimited && count >= limit.Limit)
                {
                    _logger?.LogWarning(
                        "Branch creation denied for tenant {TenantId} (store {StoreId}): branch limit reached ({CurrentCount} of {Limit}).",
                        tenantId, store.Id, count, limit.Limit);
                    return Fail<StoreBranchDto>("store.branch_limit_reached",
                        $"The plan allows {limit.Limit} branch(es) and the store already has {count}; close a branch or upgrade the plan.", 409);
                }
                var existingCodes = await _db.Branches.AsNoTracking()
                    .Where(x => x.StoreId == store.Id).Select(x => x.Code).ToListAsync(ct);
                if (existingCodes.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
                {
                    if (explicitCode is not null)
                        return Fail<StoreBranchDto>("store.branch_code_taken",
                            "That branch code is already in use within this store.", 409);
                    // OB-11 derived collision: suffix -2, -3, … (truncating
                    // the base to fit 80) instead of refusing the branch.
                    for (var n = 2; ; n++)
                    {
                        var suffix = $"-{n}";
                        var candidate = TruncateSlug(code, 80 - suffix.Length) + suffix;
                        if (existingCodes.All(c => !string.Equals(c, candidate, StringComparison.OrdinalIgnoreCase)))
                        {
                            code = candidate;
                            break;
                        }
                    }
                }

                var row = new StoreBranch
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store.Id, Name = name, Code = code,
                    // The first live branch is the Main branch (STR-FR-014): with no
                    // non-Closed branch in existence there is no Main, so this one is.
                    IsMain = count == 0,
                    // WhatsApp stored canonical (+92…), never as typed
                    // (audit S7); blank → null, inheriting the store's.
                    Phone = CleanText(request.Phone), WhatsAppNumber = StoreWhatsAppNumber.Normalize(request.WhatsAppNumber),
                    Email = CleanText(request.Email),
                    Latitude = request.Latitude, Longitude = request.Longitude, Timezone = timezone,
                    Status = StoreBranchStatus.Draft, CreatedAtUtc = UtcNow, CreatedBy = ActorId
                };
                if (request.Address is not null) ApplyAddress(row, request.Address);
                _db.Branches.Add(row);
                StageBranchAudit(store, row, "branch.created", null);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger?.LogInformation("Branch {BranchId} created for store {StoreId} of tenant {TenantId}.",
                    row.Id, store.Id, tenantId);
                return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreBranchDto>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A create that raced past the checks lost to a unique index; re-reading
            // distinguishes the per-store code rule from the Main-index race
            // (D-036 catch discipline).
            _db.ChangeTracker.Clear();
            if (await _db.Branches.AsPlatformAdmin().AnyAsync(x => x.StoreId == store!.Id && x.Code.ToLower() == code.ToLower(), ct))
                return Fail<StoreBranchDto>("store.branch_code_taken",
                    "That branch code is already in use within this store.", 409);
            return ConcurrencyConflict<StoreBranchDto>();
        }
    }

    public async Task<StoreResult<StoreBranchListDto>> ListBranchesAsync(int page, int pageSize, string? search = null, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreBranchListDto>(StorePermissionNames.View, fresh: false, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchListDto>(tenantId, forWrite: false, ct);
        if (storeFailure is not null) return storeFailure;

        var (normalizedPage, normalizedSize) = NormalizePage(page, pageSize);
        // Main first (it is the storefront default), then creation order — a stable,
        // explainable list for the owner, not an arbitrary database order.
        var query = _db.Branches.Where(x => x.StoreId == store!.Id);
        // D-153: branch-only holders list only their branches.
        IReadOnlyList<Guid>? authorizedBranches = null;
        if (_branchGuard is not null && !IsSystemCall)
            authorizedBranches = await _branchGuard.AuthorizedBranchIdsAsync(StorePermissionNames.View, ct);
        if (authorizedBranches is not null)
            query = query.Where(x => authorizedBranches.Contains(x.Id));
        // B-25(b): the search leg, the products/orders pattern — a contains
        // over the branch name and its code.
        var term = CleanText(search);
        if (term is not null)
        {
            var lowered = term.ToLowerInvariant();
            query = query.Where(x => x.Name.ToLower().Contains(lowered) || x.Code.ToLower().Contains(lowered));
        }
        query = query.OrderByDescending(x => x.IsMain).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id);
        var total = await query.CountAsync(ct);
        var rows = await query.Skip((normalizedPage - 1) * normalizedSize).Take(normalizedSize).ToListAsync(ct);
        var branchCount = authorizedBranches is null
            ? await _db.Branches.CountAsync(
                x => x.StoreId == store!.Id && x.Status != StoreBranchStatus.Closed, ct)
            : await _db.Branches.CountAsync(
                x => x.StoreId == store!.Id && x.Status != StoreBranchStatus.Closed
                     && authorizedBranches.Contains(x.Id), ct);
        var limit = await _entitlements.GetBranchLimitAsync(tenantId, ct);
        return StoreResult<StoreBranchListDto>.Success(new StoreBranchListDto(
            rows.Select(x => ToBranchDto(x, store!)).ToArray(), normalizedPage, normalizedSize, total,
            branchCount, limit.IsUnlimited ? null : limit.Limit, limit.IsUnlimited,
            !limit.IsUnlimited && branchCount > limit.Limit));
    }

    public async Task<StoreResult<IReadOnlyList<StoreBranchSummaryDto>>> ListBranchSummariesAsync(
        CancellationToken ct = default)
    {
        // B6: any-of store.view / catalog.view — the catalog-only manager's
        // branch chips, without widening store-settings access (the full
        // list and every branch detail stay store.view).
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<IReadOnlyList<StoreBranchSummaryDto>>(
            fresh: false, ct, StorePermissionNames.View, StorePermissionNames.CatalogView);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<IReadOnlyList<StoreBranchSummaryDto>>(
            tenantId, forWrite: false, ct);
        if (storeFailure is not null) return storeFailure;
        var rows = await _db.Branches.AsNoTracking()
            .Where(x => x.StoreId == store!.Id)
            .OrderByDescending(x => x.IsMain).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new StoreBranchSummaryDto(x.Id, x.Name, x.Code, x.IsMain, x.Status, x.DeliveryPaused))
            .ToListAsync(ct);
        // D-153: summaries intersect with branches the caller may view
        // (tenant store.view/catalog.view = all; branch grants = theirs).
        if (_branchGuard is not null && !IsSystemCall)
        {
            var byStoreView = await _branchGuard.AuthorizedBranchIdsAsync(StorePermissionNames.View, ct);
            var byCatalogView = await _branchGuard.AuthorizedBranchIdsAsync(StorePermissionNames.CatalogView, ct);
            if (byStoreView is not null && byCatalogView is not null)
            {
                var allowed = byStoreView.Concat(byCatalogView).ToHashSet();
                rows = rows.Where(x => allowed.Contains(x.Id)).ToList();
            }
        }
        return StoreResult<IReadOnlyList<StoreBranchSummaryDto>>.Success(rows);
    }

    public async Task<StoreResult<StoreBranchDto>> GetBranchAsync(Guid branchId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreBranchDto>(StorePermissionNames.View, fresh: false, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: false, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();
        if (await GuardBranchViewAsync<StoreBranchDto>(row.Id, ct) is { } branchGuard) return branchGuard;
        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
    }

    public async Task<StoreResult<StoreBranchDto>> UpdateBranchAsync(Guid branchId, UpdateBranchRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<StoreBranchDto>(fresh: true, ct, StorePermissionNames.Manage, StorePermissionNames.BranchManage);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<StoreBranchDto>("store.validation", "Branch details are required.");
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();
        if (await GuardBranchWriteAsync<StoreBranchDto>(branchId, ct) is { } branchWriteGuard) return branchWriteGuard;
        if (request.ExpectedConcurrencyStamp is { } expectedStamp && expectedStamp != row.ConcurrencyStamp)
            return ConcurrencyConflict<StoreBranchDto>();

        // Shape validation (FluentValidation Stage 4) at the position the former
        // inline checks ran: UpdateBranchRequestValidator lifts the name, contacts
        // and timezone checks verbatim; the cleaned values are recomputed with
        // the same helpers below.
        if (await FirstValidationErrorAsync(_updateBranchValidator, request, ct) is { } validation)
            return Fail<StoreBranchDto>("store.validation", validation);
        if (row.Status == StoreBranchStatus.Closed)
            return Fail<StoreBranchDto>("store.invalid_transition", "A Closed branch can no longer be changed.", 409);
        if (row.Status == StoreBranchStatus.Active
            && CleanText(request.Phone) is null
            && StoreWhatsAppNumber.Normalize(request.WhatsAppNumber) is null)
            return Fail<StoreBranchDto>("store.incomplete", "An open branch must keep a phone or WhatsApp number customers can reach. Suspend the branch first if you need to remove it.", 409);
        // OB-07 keep-complete: WhatsApp ordering hands off to this
        // number — an open branch with that channel on must keep it.
        if (row.Status == StoreBranchStatus.Active && row.WhatsAppOrderingEnabled
            && StoreWhatsAppNumber.Normalize(request.WhatsAppNumber) is null)
            return Fail<StoreBranchDto>("store.incomplete", "WhatsApp ordering is on for this open branch, so it must keep its WhatsApp number. Turn WhatsApp ordering off first, or suspend the branch.", 409);
        var name = CleanText(request.Name)!;
        var timezone = NormalizeBranchTimezone(request.Timezone)!;

        // Full replace: a null contact clears the branch's own copy (no inheritance).
        // Code is not in the request — it is immutable in ST-03 (D-049).
        row.Name = name;
        row.Phone = CleanText(request.Phone);
        // WhatsApp stored canonical (+92…); blank clears branch copy.
        row.WhatsAppNumber = StoreWhatsAppNumber.Normalize(request.WhatsAppNumber);
        row.Email = CleanText(request.Email);
        row.Timezone = timezone;
        Touch(row);
        StageBranchAudit(store!, row, "branch.updated", null);
        if (await TrySaveAsync<StoreBranchDto>(ct) is { } conflict) return conflict;
        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
    }

    public async Task<StoreResult<StoreBranchDto>> UpdateBranchAddressAsync(Guid branchId, UpdateBranchAddressRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<StoreBranchDto>(fresh: true, ct, StorePermissionNames.Manage, StorePermissionNames.BranchManage);
        if (preambleFailure is not null) return preambleFailure;
        // D-146A: a null (or all-empty) address is the explicit clear —
        // full-replace PUT semantics, back to the bare-Draft no-address
        // state. A partially-filled address still hits the STR-FR-010
        // required set in the validator below.
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();
        if (await GuardBranchWriteAsync<StoreBranchDto>(branchId, ct) is { } branchWriteGuard) return branchWriteGuard;
        if (request?.ExpectedConcurrencyStamp is { } expectedStamp && expectedStamp != row.ConcurrencyStamp)
            return ConcurrencyConflict<StoreBranchDto>();
        // Shape validation (FluentValidation Stage 4) at the position the former
        // ValidateAddress call ran: UpdateBranchAddressRequestValidator carries
        // the address through StoreBranchAddressDtoValidator, which delegates to
        // that same lifted helper. (The request?.Address null guard above stays:
        // it answers before store resolution, exactly as before.)
        if (await FirstValidationErrorAsync(_updateBranchAddressValidator, request ?? new UpdateBranchAddressRequest(null), ct) is { } addressError)
            return Fail<StoreBranchDto>("store.validation", addressError);
        if (row.Status == StoreBranchStatus.Closed)
            return Fail<StoreBranchDto>("store.invalid_transition", "A Closed branch can no longer be changed.", 409);
        if (row.Status == StoreBranchStatus.Active && IsEmptyAddress(request?.Address ?? EmptyAddress))
            return Fail<StoreBranchDto>("store.incomplete", "An open branch must keep its address. Suspend the branch first if you need to remove it.", 409);

        ApplyAddress(row, request?.Address ?? EmptyAddress);
        Touch(row);
        StageBranchAudit(store!, row, "branch.address_updated", null);
        if (await TrySaveAsync<StoreBranchDto>(ct) is { } conflict) return conflict;
        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
    }

    public async Task<StoreResult<StoreBranchDto>> UpdateBranchLocationAsync(Guid branchId, UpdateBranchLocationRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<StoreBranchDto>(fresh: true, ct, StorePermissionNames.Manage, StorePermissionNames.BranchManage);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<StoreBranchDto>("store.validation", "Branch location details are required.");
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();
        if (await GuardBranchWriteAsync<StoreBranchDto>(branchId, ct) is { } branchWriteGuard) return branchWriteGuard;
        // Shape validation (FluentValidation Stage 4): UpdateBranchLocationRequestValidator
        // delegates to the lifted ValidateLocation helper verbatim.
        if (await FirstValidationErrorAsync(_updateBranchLocationValidator, request, ct) is { } locationError)
            return Fail<StoreBranchDto>("store.validation", locationError);
        if (row.Status == StoreBranchStatus.Closed)
            return Fail<StoreBranchDto>("store.invalid_transition", "A Closed branch can no longer be changed.", 409);
        if (row.Status == StoreBranchStatus.Active && (request.Latitude is null || request.Longitude is null))
            return Fail<StoreBranchDto>("store.incomplete", "An open branch must keep its place on the map (the pin). Suspend the branch first if you need to remove it.", 409);

        row.Latitude = request.Latitude;
        row.Longitude = request.Longitude;
        Touch(row);
        StageBranchAudit(store!, row, "branch.location_updated", null);
        if (await TrySaveAsync<StoreBranchDto>(ct) is { } conflict) return conflict;
        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
    }

    // ---------------------------------------------------------------------------
    // SetMain — an explicit, atomic owner action (STR-FR-014), never a silent
    // side-effect of another operation. Under the per-store lock the swap is
    // clear-then-set in two saves: PostgreSQL checks the non-deferrable partial
    // unique index per row, so the old Main must release the flag before the new
    // one takes it.
    // ---------------------------------------------------------------------------

    public async Task<StoreResult<StoreBranchDto>> SetMainBranchAsync(Guid branchId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreBranchDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();
        if (row.Status == StoreBranchStatus.Closed)
            return Fail<StoreBranchDto>("store.invalid_transition", "A Closed branch cannot be designated the main branch.", 409);
        if (row.IsMain) return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!)); // already main: no change

        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await TakeBranchLockAsync(store!.Id, ct);
                // Re-read under the lock: a concurrent SetMain/close may have moved
                // the landscape since the preamble load.
                await _db.Entry(row).ReloadAsync(ct);
                if (row.Status == StoreBranchStatus.Closed)
                    return Fail<StoreBranchDto>("store.invalid_transition", "A Closed branch cannot be designated the main branch.", 409);
                var mainChanged = false;
                if (!row.IsMain)
                {
                    var current = await _db.Branches.FirstOrDefaultAsync(
                        x => x.StoreId == store.Id && x.IsMain && x.Status != StoreBranchStatus.Closed && x.Id != row.Id, ct);
                    if (current is not null)
                    {
                        current.IsMain = false;
                        Touch(current);
                        await _db.SaveChangesAsync(ct);
                    }
                    row.IsMain = true;
                    Touch(row);
                    StageBranchAudit(store, row, "branch.main_changed",
                        $"Main branch changed from '{current?.Code ?? "none"}' to '{row.Code}'.");
                    await _db.SaveChangesAsync(ct);
                    mainChanged = true;
                }
                await tx.CommitAsync(ct);
                if (mainChanged)
                    _logger?.LogInformation("Main branch of store {StoreId} (tenant {TenantId}) changed to branch {BranchId}.",
                        store.Id, tenantId, row.Id);
                return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreBranchDto>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreBranchDto>();
        }
    }

    // ---------------------------------------------------------------------------
    // Lifecycle — the store's four-state graph on branches. Suspend and Close run
    // under the per-store lock because both can touch the Main landscape: the
    // current Main may only be suspended or closed after a successor has been
    // designated (STR-FR-014), unless it is the last non-Closed branch. Closing
    // also releases the Main flag — a Closed branch is history, and the flag
    // belongs to the living set the partial index guards.
    // ---------------------------------------------------------------------------

    public Task<StoreResult<StoreBranchDto>> ActivateBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default)
        => ChangeBranchStatusAsync(branchId, request, new[] { StoreBranchStatus.Draft }, StoreBranchStatus.Active, "branch.activated", ct);

    public Task<StoreResult<StoreBranchDto>> SuspendBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default)
        => ChangeBranchStatusAsync(branchId, request, new[] { StoreBranchStatus.Active }, StoreBranchStatus.Suspended, "branch.suspended", ct);

    public Task<StoreResult<StoreBranchDto>> ReactivateBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default)
        => ChangeBranchStatusAsync(branchId, request, new[] { StoreBranchStatus.Suspended }, StoreBranchStatus.Active, "branch.reactivated", ct);

    public Task<StoreResult<StoreBranchDto>> CloseBranchAsync(Guid branchId, ChangeBranchStatusRequest request, CancellationToken ct = default)
        => ChangeBranchStatusAsync(branchId, request,
            new[] { StoreBranchStatus.Draft, StoreBranchStatus.Active, StoreBranchStatus.Suspended },
            StoreBranchStatus.Closed, "branch.closed", ct);

    private async Task<StoreResult<StoreBranchDto>> ChangeBranchStatusAsync(Guid branchId, ChangeBranchStatusRequest? request,
        StoreBranchStatus[] allowedFrom, StoreBranchStatus target, string operation, CancellationToken ct)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreBranchDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        // Shape validation (FluentValidation Stage 4): ChangeBranchStatusRequestValidator
        // is deliberately rule-free (the reason is truncated by CleanReason, never
        // rejected), so this execution point can never fail today; it exists so the
        // funnel validates through the same service-boundary point as every operation.
        if (await FirstValidationErrorAsync(_changeBranchStatusValidator, request ?? new ChangeBranchStatusRequest(), ct) is { } statusValidation)
            return Fail<StoreBranchDto>("store.validation", statusValidation);
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();

        if (target is not (StoreBranchStatus.Suspended or StoreBranchStatus.Closed))
        {
            if (!allowedFrom.Contains(row.Status))
                return Fail<StoreBranchDto>("store.invalid_transition",
                    $"A {row.Status} branch cannot become {target}; the transition is not part of the branch lifecycle.", 409);
            // Draft→Active is an ADDITION against the current
            // branch limit: branches already Active when a
            // downgrade landed are grandfathered (never closed),
            // but opening a Draft beyond the limit the plan now
            // allows is refused plainly. The count is every
            // non-Closed branch other than this Draft — the
            // creation/usage counting rule — so suspending the
            // Active branch cannot free a slot for the Draft and
            // then reactivating it land over the limit.
            // Suspended→Active is a return of an existing branch
            // and is not gated here.
            // The whole activation runs under the per-store
            // branch lock with the limit re-resolved inside it,
            // like creation, so two Drafts cannot both slip past.
            if (target == StoreBranchStatus.Active
                && row.Status == StoreBranchStatus.Draft)
            {
                var activationStrategy = _db.Database.CreateExecutionStrategy();
                try
                {
                    return await activationStrategy.ExecuteAsync(async () =>
                    {
                        await using var tx = await _db.Database.BeginTransactionAsync(ct);
                        await TakeBranchLockAsync(store!.Id, ct);
                        await _db.Entry(row).ReloadAsync(ct);
                        if (row.Status != StoreBranchStatus.Draft)
                            return Fail<StoreBranchDto>("store.invalid_transition",
                                $"A {row.Status} branch cannot become {target}; the transition is not part of the branch lifecycle.", 409);
                        // Completeness first: readiness reader and
                        // activation refusal agree on the code.
                        if (await BranchMissingAsync(store!, row, ct) is { Count: > 0 } missing)
                            return Fail<StoreBranchDto>("store.incomplete",
                                IncompleteMessage("This branch", missing), 409);
                        var limit = await _entitlements.GetBranchLimitAsync(tenantId, ct);
                        var otherCount = await _db.Branches.CountAsync(
                            x => x.StoreId == store.Id && x.Id != row.Id
                                && x.Status != StoreBranchStatus.Closed, ct);
                        if (!limit.IsUnlimited && otherCount >= limit.Limit)
                            return Fail<StoreBranchDto>("store.branch_limit_reached",
                                limit.Limit == 0
                                    ? "Your plan does not include branches, so this branch cannot be opened. Upgrade the plan to open it."
                                    : $"Your plan allows {limit.Limit} branch(es) and the store already has {otherCount} other branch(es), so this branch cannot be opened yet. Close another branch or upgrade the plan.", 409);
                        row.Status = target;
                        row.PausedAtUtc = null;
                        row.PausedUntilUtc = null;
                        row.DeliveryPaused = false;
                        Touch(row);
                        StageBranchAudit(store!, row, operation, request?.Reason);
                        await _db.SaveChangesAsync(ct);
                        await tx.CommitAsync(ct);
                        _logger?.LogInformation("Branch {BranchId} of store {StoreId} (tenant {TenantId}) changed status from {FromStatus} to {ToStatus}.",
                            row.Id, store!.Id, tenantId, StoreBranchStatus.Draft, target);
                        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
                    });
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.ChangeTracker.Clear();
                    return ConcurrencyConflict<StoreBranchDto>();
                }
            }
            // Completeness-before-public gate (owner directive 2026-12-10):
            // entering Active is opening to customers, so the branch must be
            // complete first — address, map pin, contact, hours, a way to
            // order, a defined delivery area when delivery is on, a way to
            // pay (StoreService.Completeness). Guards reactivation too:
            // configuration can be cleared while Suspended.
            if (target == StoreBranchStatus.Active
                && await BranchMissingAsync(store!, row, ct) is { Count: > 0 } missing)
                return Fail<StoreBranchDto>("store.incomplete",
                    IncompleteMessage("This branch", missing), 409);
            var fromStatus = row.Status;
            row.Status = target;
            // OB-14: a lifecycle move lands unpaused (pause is an
            // Active-branch lever only).
            row.PausedAtUtc = null;
            row.PausedUntilUtc = null;
            row.DeliveryPaused = false;
            Touch(row);
            StageBranchAudit(store!, row, operation, request?.Reason);
            if (await TrySaveAsync<StoreBranchDto>(ct) is { } conflict) return conflict;
            _logger?.LogInformation("Branch {BranchId} of store {StoreId} (tenant {TenantId}) changed status from {FromStatus} to {ToStatus}.",
                row.Id, store!.Id, tenantId, fromStatus, target);
            return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
        }

        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await TakeBranchLockAsync(store!.Id, ct);
                await _db.Entry(row).ReloadAsync(ct);
                if (!allowedFrom.Contains(row.Status))
                    return Fail<StoreBranchDto>("store.invalid_transition",
                        $"A {row.Status} branch cannot become {target}; the transition is not part of the branch lifecycle.", 409);
                if (row.IsMain && await _db.Branches.AnyAsync(
                        x => x.StoreId == store.Id && x.Status != StoreBranchStatus.Closed && x.Id != row.Id, ct))
                    return Fail<StoreBranchDto>("store.invalid_transition",
                        $"Designate another main branch before {(target == StoreBranchStatus.Closed ? "closing" : "suspending")} the current main branch.", 409);

                var fromStatus = row.Status;
                row.Status = target;
                // OB-14: suspend/close clear any manual pause.
                row.PausedAtUtc = null;
                row.PausedUntilUtc = null;
                row.DeliveryPaused = false;
                if (target == StoreBranchStatus.Closed) row.IsMain = false;
                Touch(row);
                // A-02 lifecycle hook (D-134): Close kills the branch's
                // printed code in the SAME save — its live branch-scope QR
                // is revoked with reason "branch_closed", one staged audit
                // row under this single branch.closed operation. Suspend
                // does NOT revoke (see the store funnel's note).
                if (target == StoreBranchStatus.Closed)
                    await RevokeLiveBranchQrOnBranchCloseAsync(store, row, ct);
                StageBranchAudit(store, row, operation, request?.Reason);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger?.LogInformation("Branch {BranchId} of store {StoreId} (tenant {TenantId}) changed status from {FromStatus} to {ToStatus}.",
                    row.Id, store.Id, tenantId, fromStatus, target);
                return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreBranchDto>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreBranchDto>();
        }
    }

    // ---------------------------------------------------------------------------
    // Branch helpers
    // ---------------------------------------------------------------------------

    private void Touch(StoreBranch row)
    {
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private void StageBranchAudit(Domain.Store store, StoreBranch branch, string operation, string? reason)
    {
        _db.AuditLogs.Add(new StoreAuditLog
        {
            Id = Guid.NewGuid(), TenantId = store.TenantId, StoreId = store.Id, BranchId = branch.Id,
            Operation = operation, EntityType = "branch", EntityId = branch.Id.ToString("N"),
            ActorId = ActorId, Reason = CleanReason(reason), OccurredAtUtc = UtcNow
        });
    }

    private static StoreBranchDto ToBranchDto(StoreBranch row, Domain.Store store) => new(
        row.Id, row.StoreId, row.TenantId, row.Name, row.Code, row.IsMain,
        row.Phone, row.WhatsAppNumber, row.Email,
        // Per-level copies (C-A07): resolved echoes branch-own only.
        row.Phone, row.WhatsAppNumber,
        new StoreBranchAddressDto(row.Country, row.Province, row.District, row.City,
            row.Locality, row.Street, row.Building, row.Landmark, row.PostalCode),
        row.Latitude, row.Longitude, row.Timezone,
        row.DineInEnabled, row.TakeawayEnabled, row.WhatsAppOrderingEnabled,
        row.Status, row.CreatedAtUtc, row.UpdatedAtUtc,
        row.CashAtCounterEnabled, row.CashOnDeliveryEnabled, row.TableSessionLifetimeHours,
        row.PausedAtUtc, row.PausedUntilUtc, row.ConcurrencyStamp, row.DeliveryPaused);

    // Internal since FluentValidation Stage 4: the branch validators delegate to it verbatim.
    internal static string? ValidateBranchContacts(string? phone, string? whatsApp, string? email)
    {
        if (!IsPlausibleContactNumber(phone)) return "The branch contact phone number is not a plausible phone number.";
        // WhatsApp is stricter than the display phone (public-ordering
        // program, audit S7): it is the wa.me handoff recipient, so a
        // supplied number must be a Pakistani mobile the save path can
        // normalize to +92… (StoreWhatsAppNumber). Blank stays valid.
        if (!string.IsNullOrWhiteSpace(whatsApp)
            && StoreWhatsAppNumber.Normalize(whatsApp) is null)
            return "The branch WhatsApp number must be a valid Pakistani mobile number (for example 0300 1234567).";
        if (!IsPlausibleEmail(email)) return "The branch email address is not a valid email address.";
        return null;
    }

    /// <summary>An asserted address must carry the STR-FR-010 required set
    /// (country, province/region, district, city, street details); every field is
    /// length-capped to its column. Country defaults to 'PK' and must be a
    /// two-letter code — the launch market is Pakistan/AJK, and the shape check
    /// keeps free text out of a field discovery will later filter on.</summary>
    // Internal since FluentValidation Stage 4: StoreBranchAddressDtoValidator delegates to it verbatim.
    internal static string? ValidateAddress(StoreBranchAddressDto address)
    {
        // D-146A: the all-empty shape is the clear, not an asserted address —
        // the required set below applies only once something is asserted.
        if (IsEmptyAddress(address)) return null;
        var country = (CleanText(address.Country) ?? "PK").ToUpperInvariant();
        if (country.Length != 2 || country.Any(c => c is < 'A' or > 'Z'))
            return "The address country must be a two-letter country code.";
        if (CleanText(address.Province) is null) return "The address province or region is required.";
        if (CleanText(address.Province) is { Length: > 80 }) return "The address province or region must be at most 80 characters.";
        if (CleanText(address.District) is null) return "The address district is required.";
        if (CleanText(address.District) is { Length: > 80 }) return "The address district must be at most 80 characters.";
        if (CleanText(address.City) is null) return "The address city or town is required.";
        if (CleanText(address.City) is { Length: > 80 }) return "The address city or town must be at most 80 characters.";
        if (CleanText(address.Street) is null) return "The address street details are required.";
        if (CleanText(address.Street) is { Length: > 200 }) return "The address street details must be at most 200 characters.";
        if (CleanText(address.Locality) is { Length: > 120 }) return "The address locality must be at most 120 characters.";
        if (CleanText(address.Building) is { Length: > 120 }) return "The address building must be at most 120 characters.";
        if (CleanText(address.Landmark) is { Length: > 160 }) return "The address landmark must be at most 160 characters.";
        if (CleanText(address.PostalCode) is { Length: > 16 }) return "The address postal code must be at most 16 characters.";
        return null;
    }

    /// <summary>The cleared address (D-146A): every field empty; ApplyAddress
    /// nulls them all and the country falls back to the PK default, exactly
    /// the state of a branch created without an address.</summary>
    private static readonly StoreBranchAddressDto EmptyAddress =
        new(null, null, null, null, null, null, null, null, null);

    /// <summary>True when the address asserts nothing (D-146A clear shape):
    /// every field empty. Country alone does not assert an address.</summary>
    internal static bool IsEmptyAddress(StoreBranchAddressDto address)
        => CleanText(address.Province) is null && CleanText(address.District) is null
           && CleanText(address.City) is null && CleanText(address.Locality) is null
           && CleanText(address.Street) is null && CleanText(address.Building) is null
           && CleanText(address.Landmark) is null && CleanText(address.PostalCode) is null;

    private static void ApplyAddress(StoreBranch row, StoreBranchAddressDto address)
    {
        row.Country = (CleanText(address.Country) ?? "PK").ToUpperInvariant();
        row.Province = CleanText(address.Province);
        row.District = CleanText(address.District);
        row.City = CleanText(address.City);
        row.Locality = CleanText(address.Locality);
        row.Street = CleanText(address.Street);
        row.Building = CleanText(address.Building);
        row.Landmark = CleanText(address.Landmark);
        row.PostalCode = CleanText(address.PostalCode);
    }

    /// <summary>The marker rules (STR-FR-011): both coordinates or neither, inside
    /// their ranges, and never the (0,0) placeholder a client sends when it has no
    /// real fix. The database check constraints are the backstop, not the rule.</summary>
    // Internal since FluentValidation Stage 4: the location validators delegate to it verbatim.
    internal static string? ValidateLocation(decimal? latitude, decimal? longitude, string subject = "branch")
    {
        if (latitude is null && longitude is null) return null;
        if (latitude is null || longitude is null)
            return "Latitude and longitude must be supplied together, or both omitted.";
        if (latitude is < -90m or > 90m) return "Latitude must be between -90 and 90.";
        if (longitude is < -180m or > 180m) return "Longitude must be between -180 and 180.";
        if (latitude == 0m && longitude == 0m)
            return $"The location marker cannot be (0, 0); supply the {subject}'s real coordinates or none.";
        return null;
    }

    /// <summary>Branch timezone (STR-FR-013): blank means the platform default
    /// Asia/Karachi; a supplied value must resolve as an IANA id. Returns null for
    /// an unrecognized id — the caller turns that into store.validation.</summary>
    // Internal since FluentValidation Stage 4: the branch validators call it verbatim.
    internal static string? NormalizeBranchTimezone(string? timezone)
    {
        var clean = CleanText(timezone) ?? "Asia/Karachi";
        return TimeZoneInfo.TryFindSystemTimeZoneById(clean, out _) ? clean : null;
    }
}
