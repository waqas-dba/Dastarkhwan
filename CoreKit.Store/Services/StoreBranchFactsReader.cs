using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Store.Services;

/// <summary>Trusted branch-facts read for Delivery's branch port. Separate
/// from StoreResolver on purpose: StoreResolver composes delivery settings
/// through IDeliveryService, whose branch port reads these facts — one
/// class behind both would be a DI cycle. Explicit tenant, missing = null.</summary>
public sealed class StoreBranchFactsReader : IStoreBranchFactsReader, IStoreBranchScopeReader
{
    private readonly StoreDbContext _db;
    public StoreBranchFactsReader(StoreDbContext db) => _db = db;

    public async Task<StoreBranchFactsDto?> GetBranchFactsAsync(
        Guid tenantId, Guid branchId, CancellationToken ct = default)
    {
        var branch = await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == branchId)
            .Select(x => new
            {
                x.Id, x.StoreId, x.Name, x.Latitude, x.Longitude, x.Status,
                x.DineInEnabled, x.TakeawayEnabled, x.WhatsAppOrderingEnabled,
                x.CashOnDeliveryEnabled, x.DeliveryPaused
            })
            .FirstOrDefaultAsync(ct);
        if (branch is null) return null;
        var storeStatus = await _db.Stores.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.Id == branch.StoreId && x.TenantId == tenantId)
            .Select(x => (StoreStatus?)x.Status)
            .FirstOrDefaultAsync(ct);
        if (storeStatus is null) return null;
        return new StoreBranchFactsDto(branch.Id, branch.Name, branch.Latitude, branch.Longitude,
            storeStatus == StoreStatus.Closed, branch.Status == StoreBranchStatus.Closed,
            branch.Status == StoreBranchStatus.Active,
            branch.DineInEnabled || branch.TakeawayEnabled || branch.WhatsAppOrderingEnabled,
            branch.CashOnDeliveryEnabled, branch.DeliveryPaused);
    }

    public async Task<IReadOnlyList<StoreBranchFactsDto>> GetBranchFactsAsync(
        Guid tenantId, IReadOnlyList<Guid> branchIds, CancellationToken ct = default)
    {
        if (branchIds.Count == 0) return Array.Empty<StoreBranchFactsDto>();
        // One joined query for the whole set (M6: no per-branch N+1).
        var rows = await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId && branchIds.Contains(x.Id))
            .Join(_db.Stores.AsPlatformAdmin().AsNoTracking()
                    .Where(s => s.TenantId == tenantId),
                b => b.StoreId, s => s.Id,
                (b, s) => new
                {
                    b.Id, b.Name, b.Latitude, b.Longitude, BranchStatus = b.Status, StoreStatus = s.Status,
                    b.DineInEnabled, b.TakeawayEnabled, b.WhatsAppOrderingEnabled, b.CashOnDeliveryEnabled, b.DeliveryPaused
                })
            .ToListAsync(ct);
        return rows.Select(r => new StoreBranchFactsDto(r.Id, r.Name, r.Latitude, r.Longitude,
            r.StoreStatus == StoreStatus.Closed, r.BranchStatus == StoreBranchStatus.Closed,
            r.BranchStatus == StoreBranchStatus.Active,
            r.DineInEnabled || r.TakeawayEnabled || r.WhatsAppOrderingEnabled,
            r.CashOnDeliveryEnabled, r.DeliveryPaused)).ToArray();
    }

    public async Task<StoreBranchScopeDto?> GetBranchScopeAsync(Guid branchId, CancellationToken ct = default)
        => await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.Id == branchId)
            .Select(x => new StoreBranchScopeDto(x.Id, x.TenantId, x.Status))
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<Guid>> ListBranchIdsAsync(Guid tenantId, CancellationToken ct = default)
        => await _db.Branches.AsPlatformAdmin().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.IsMain).ThenBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => x.Id)
            .ToListAsync(ct);
}
