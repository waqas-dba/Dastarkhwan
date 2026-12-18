using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>Trusted order-facts read for Delivery's order port. Separate
/// from OrderService on purpose: OrderService composes delivery state
/// through IDeliveryService, whose order port reads these facts — one
/// class behind both would be a DI cycle. Explicit tenant; missing = null.</summary>
public sealed class OrderDeliveryFactsReader : IOrderDeliveryFactsReader
{
    private readonly OrdersDbContext _db;
    public OrderDeliveryFactsReader(OrdersDbContext db) => _db = db;

    private static OrderDeliveryFactsDto ToDto(Order o) => new(
        o.Id, o.TenantId, o.BranchId, o.OrderNumber, o.OrderType, o.OrderStatus,
        o.CustomerName, o.CustomerPhone, o.DeliveryAddress, o.DeliveryInstructions,
        o.DeliveryLatitude, o.DeliveryLongitude, o.Total, o.Currency,
        o.DeliveryCharge, o.CreatedAtUtc, o.DeliveryZoneName);

    public async Task<OrderDeliveryFactsDto?> GetOrderFactsAsync(
        Guid tenantId, Guid orderId, CancellationToken ct = default)
    {
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == orderId, ct);
        return order is null ? null : ToDto(order);
    }

    /// <summary>Active-board cap (audit D-04).</summary>
    public const int MaxActiveBoardOrders = 200;

    /// <summary>Board facts: two separately-bounded sets merged
    /// newest-first. ACTIVE (non-terminal) delivery orders are capped at
    /// the OLDEST 200 — the longest-waiting live work boards first, so a
    /// stuck backlog cannot grow the payload without limit — with the
    /// true active total and a truncation flag so the board can say
    /// "showing X of Y" instead of silently hiding live work. COMPLETED
    /// orders (the Delivered tab) are bounded to the newest 200.
    /// Cancelled/Rejected never board.</summary>
    public async Task<OrderDeliveryBoardFactsDto> ListDeliveryOrderFactsAsync(
        Guid tenantId, Guid? branchId, CancellationToken ct = default)
    {
        var q = _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.OrderType == OrderType.Delivery
                        && x.OrderStatus != OrderStatus.Cancelled
                        && x.OrderStatus != OrderStatus.Rejected);
        if (branchId is { } bid) q = q.Where(x => x.BranchId == bid);
        var activeQuery = q.Where(x => x.OrderStatus != OrderStatus.Completed);
        var totalActive = await activeQuery.CountAsync(ct);
        var active = await activeQuery
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Take(MaxActiveBoardOrders).ToListAsync(ct);
        var completed = await q
            .Where(x => x.OrderStatus == OrderStatus.Completed)
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Take(200).ToListAsync(ct);
        var items = active.Concat(completed)
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Select(ToDto).ToArray();
        return new OrderDeliveryBoardFactsDto(items, totalActive, totalActive > active.Count);
    }
}
