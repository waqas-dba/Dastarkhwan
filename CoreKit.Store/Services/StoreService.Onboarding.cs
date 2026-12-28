using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// J-02 (H-06): store + main branch as ONE resumable onboarding step.
/// CreateStoreAsync alone can strand a new owner in the store-without-
/// branch dead state ("No branch yet") when onboarding is interrupted
/// between the two calls. This operation is the composition the wizard
/// calls instead: exactly-once under retry and concurrency, tenant
/// scope always server-side (the caller's own tenant, never a request
/// id), and no partial state — a fresh tenant gets store and main
/// branch in one transaction or neither.
///
/// Locking: the per-tenant store-create lock (CreateStoreAsync's key)
/// is taken first, then the per-store branch lock (CreateBranchAsync's
/// key) once the store row is known. No path takes them in the reverse
/// order, so the pair cannot deadlock. UNIQUE(TenantId), UNIQUE(StoreId,
/// Code) and the partial one-Main index remain the database backstops;
/// a unique race maps to a retryable concurrency conflict, and the
/// retry then returns the winner's rows (that is the resume contract).
/// </summary>
public sealed partial class StoreService
{
    public async Task<StoreResult<StoreWithMainBranchDto>> EnsureStoreWithMainBranchAsync(
        EnsureStoreWithMainBranchRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StoreWithMainBranchDto>(StorePermissionNames.Manage, fresh: true, ct) is { } denied)
            return denied;
        if (request is null)
            return Fail<StoreWithMainBranchDto>("store.validation", "Store details are required.");
        if (CurrentTenantId is not { } tenantId)
            return Fail<StoreWithMainBranchDto>("tenant.required", "A resolved tenant is required.", 400);
        if (_tenantLookup is not null && !await _tenantLookup.ExistsAsync(tenantId, ct))
            return Fail<StoreWithMainBranchDto>("store.tenant_not_found", "Tenant was not found.", 404);
        if (await GuardTenantActiveAsync<StoreWithMainBranchDto>(tenantId, ct) is { } suspended) return suspended;
        // Same shape rules as the two creations this composes.
        if (await FirstValidationErrorAsync(_createStoreValidator,
                new CreateStoreRequest(request.Name, request.Slug), ct) is { } validation)
            return Fail<StoreWithMainBranchDto>("store.validation", validation);
        var name = CleanText(request.Name)!;
        var branchName = CleanText(request.BranchName) ?? name;
        if (await FirstValidationErrorAsync(_createBranchValidator,
                new CreateBranchRequest(branchName, request.BranchCode), ct) is { } branchValidation)
            return Fail<StoreWithMainBranchDto>("store.validation", branchValidation);
        // OB-11 slug/code posture, identical to CreateStore/CreateBranch:
        // explicit stays strict, derived never blocks.
        string slug;
        if (CleanText(request.Slug) is { } explicitSlug)
        {
            var normalized = NormalizeSlug(explicitSlug);
            if (normalized is null)
                return Fail<StoreWithMainBranchDto>("store.slug_invalid",
                    "The slug must be 3-80 characters of letters, digits and hyphens.");
            if (ReservedSlugs.Contains(normalized))
                return Fail<StoreWithMainBranchDto>("store.slug_reserved",
                    "That slug is reserved for the platform and cannot be used for a store.");
            slug = normalized;
        }
        else slug = DeriveSlug(name, "shop");
        var explicitCode = CleanText(request.BranchCode);
        var code = explicitCode is not null ? NormalizeSlug(explicitCode)! : DeriveSlug(branchName, "branch");
        if (explicitCode is not null && ReservedSlugs.Contains(code))
            return Fail<StoreWithMainBranchDto>("store.branch_code_reserved",
                "That branch code is reserved for the platform and cannot be used for a branch.");

        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                if (_db.Database.ProviderName == NpgsqlProviderName)
                {
                    var lockKey = $"store:create:{tenantId:N}";
                    await _db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
                }

                var store = await _db.Stores.AsPlatformAdmin()
                    .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
                var storeCreated = false;
                if (store is null)
                {
                    if (await SlugTakenAsync(slug, excludingStoreId: null, ct))
                    {
                        var failure = await SlugTakenFailureAsync(slug, excludingStoreId: null, ct);
                        return Fail<StoreWithMainBranchDto>(failure.Failure!.Code, failure.Failure.Message, failure.Failure.HttpStatus);
                    }
                    store = new Domain.Store
                    {
                        Id = Guid.NewGuid(), TenantId = tenantId, Name = name, Slug = slug,
                        DefaultCurrency = "PKR", DefaultLocale = "en-PK", IsPublic = true,
                        Status = StoreStatus.Draft, CreatedAtUtc = UtcNow, CreatedBy = ActorId
                    };
                    _db.Stores.Add(store);
                    StageAudit(store, "store.created", null);
                    storeCreated = true;
                }
                else if (store.Status == StoreStatus.Closed)
                {
                    return Fail<StoreWithMainBranchDto>("store.invalid_transition",
                        "The store is Closed; its branches can no longer be changed.", 409);
                }

                await TakeBranchLockAsync(store.Id, ct);
                var branches = storeCreated
                    ? new List<StoreBranch>()
                    : await _db.Branches.Where(x => x.StoreId == store.Id)
                        .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id).ToListAsync(ct);
                var live = branches.Where(x => x.Status != StoreBranchStatus.Closed).ToList();
                if (live.Count > 0)
                {
                    var main = live.FirstOrDefault(x => x.IsMain);
                    if (main is null)
                    {
                        // Repair, don't strand: live branches with no Main
                        // (the Main was closed) get their earliest live
                        // branch promoted, audited like SetMainBranch.
                        main = live[0];
                        main.IsMain = true;
                        Touch(main);
                        StageBranchAudit(store, main, "branch.main_changed",
                            "Main branch restored by onboarding resume.");
                        await _db.SaveChangesAsync(ct);
                    }
                    await tx.CommitAsync(ct);
                    return StoreResult<StoreWithMainBranchDto>.Success(
                        new StoreWithMainBranchDto(ToDto(store), ToBranchDto(main, store), storeCreated, false));
                }

                // No live branch: creating the main branch needs the same
                // entitlement CreateBranchAsync checks, resolved inside
                // the locks. Refusing rolls the whole step back — a fresh
                // tenant keeps NO store rather than a branchless one, and
                // the step resumes cleanly once a plan is selected.
                var limit = await _entitlements.GetBranchLimitAsync(tenantId, ct);
                if (!limit.IsUnlimited && limit.Limit == 0)
                {
                    _db.ChangeTracker.Clear();
                    return Fail<StoreWithMainBranchDto>("store.branches_not_entitled",
                        "Your plan does not include branches yet. Choose a plan first, then finish setting up your shop.", 403);
                }
                var existingCodes = branches.Select(x => x.Code).ToList();
                if (existingCodes.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
                {
                    if (explicitCode is not null)
                    {
                        _db.ChangeTracker.Clear();
                        return Fail<StoreWithMainBranchDto>("store.branch_code_taken",
                            "That branch code is already in use within this store.", 409);
                    }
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
                var branch = new StoreBranch
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store.Id,
                    Name = branchName, Code = code, IsMain = true,
                    Timezone = NormalizeBranchTimezone(null)!,
                    Status = StoreBranchStatus.Draft, CreatedAtUtc = UtcNow, CreatedBy = ActorId
                };
                _db.Branches.Add(branch);
                StageBranchAudit(store, branch, "branch.created", null);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _logger?.LogInformation(
                    "Onboarding ensure for tenant {TenantId}: store {StoreId} (created {StoreCreated}), main branch {BranchId}.",
                    tenantId, store.Id, storeCreated, branch.Id);
                return StoreResult<StoreWithMainBranchDto>.Success(
                    new StoreWithMainBranchDto(ToDto(store), ToBranchDto(branch, store), storeCreated, true));
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreWithMainBranchDto>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // A concurrent ensure/create won a unique index; the retry
            // returns the winner's store + main branch (resume contract).
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<StoreWithMainBranchDto>();
        }
    }
}
