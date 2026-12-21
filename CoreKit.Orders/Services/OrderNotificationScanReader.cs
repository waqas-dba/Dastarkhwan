using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// Trusted scan over the staff inbox for Notifications fan-out.
/// Separate narrow class (the OrderNotificationRaiser DI-cycle
/// discipline): needs only the Orders DbContext. Cross-tenant —
/// the dispatch worker calls under RLS system scope; every query
/// names its cursor explicitly and carries snapshot facts only.
/// Cursor order is PostgreSQL uuid order (memcmp), i.e. canonical
/// "N"-string ordinal order: the EF comparison/ordering below
/// evaluates in uuid order on PostgreSQL (equivalent text order on
/// SQLite), and the Notifications fan-out compares cursor edges in
/// "N" ordinal terms — never Guid.CompareTo, whose ordering is a
/// runtime detail that must not define the cursor contract.
/// </summary>
public sealed class OrderNotificationScanReader : IOrderNotificationScanReader
{
    private readonly OrdersDbContext _db;

    public OrderNotificationScanReader(OrdersDbContext db) => _db = db;

    public async Task<IReadOnlyList<OrderNotificationScanDto>> ListSinceAsync(
        DateTime afterCreatedAtUtc, Guid afterId, int batch, CancellationToken ct = default)
    {
        var rows = await _db.OrderNotifications.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.CreatedAtUtc > afterCreatedAtUtc
                || (x.CreatedAtUtc == afterCreatedAtUtc && x.Id.CompareTo(afterId) > 0))
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Take(Math.Clamp(batch, 1, 1000))
            .ToListAsync(ct);
        return rows.Select(x => new OrderNotificationScanDto(
            x.Id, x.TenantId, x.Kind, x.OrderId, x.OrderNumber,
            x.BranchId, x.CreatedAtUtc)).ToArray();
    }

    public async Task<(DateTime CreatedAtUtc, Guid Id)?> GetLatestCursorAsync(
        CancellationToken ct = default)
    {
        var latest = await _db.OrderNotifications.IgnoreQueryFilters().AsNoTracking()
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Select(x => new { x.CreatedAtUtc, x.Id })
            .FirstOrDefaultAsync(ct);
        return latest is null ? null : (latest.CreatedAtUtc, latest.Id);
    }
}
