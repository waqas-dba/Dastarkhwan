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
public sealed class StoreResolver : IStoreResolver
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
}
