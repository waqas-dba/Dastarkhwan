using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Store.Services;

/// <summary>
/// The IStoreResolver implementation: explicit-tenant reads for trusted server code in
/// other modules (the SubscriptionEntitlementReader precedent). Queries bypass the
/// tenant query filter with IgnoreQueryFilters and always name their tenant — a
/// missing store answers null, and no permission guard applies because callers are
/// composition-internal, never request-driven.
/// </summary>
public sealed class StoreResolver : IStoreResolver, IBranchResolver
{
    private readonly StoreDbContext _db;

    public StoreResolver(StoreDbContext db) => _db = db;

    public async Task<StoreSummary?> GetStoreByTenantAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Stores.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .Select(x => new StoreSummary(x.Id, x.TenantId, x.Slug, x.Status, x.IsPublic))
            .FirstOrDefaultAsync(ct);

    public async Task<StoreStatus?> GetStoreStatusAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Stores.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .Select(x => (StoreStatus?)x.Status)
            .FirstOrDefaultAsync(ct);

    // Branch resolution (ST-03) follows the same discipline: the tenant is always
    // named explicitly, so a branch id belonging to another tenant answers null —
    // indistinguishable from a branch that does not exist.

    public async Task<StoreBranchSummary?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
        => await _db.Branches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == branchId)
            .Select(x => new StoreBranchSummary(x.Id, x.StoreId, x.TenantId, x.Code, x.Name, x.Status, x.IsMain))
            .FirstOrDefaultAsync(ct);

    public async Task<StoreBranchSummary?> GetMainBranchAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Branches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.IsMain && x.Status != StoreBranchStatus.Closed)
            .Select(x => new StoreBranchSummary(x.Id, x.StoreId, x.TenantId, x.Code, x.Name, x.Status, x.IsMain))
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<StoreBranchSummary>> ListBranchesAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Branches.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.IsMain).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new StoreBranchSummary(x.Id, x.StoreId, x.TenantId, x.Code, x.Name, x.Status, x.IsMain))
            .ToListAsync(ct);
}
