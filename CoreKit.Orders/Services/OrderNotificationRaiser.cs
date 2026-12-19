using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// MVP-15 cross-module notification raise (rider assigned / COD failed).
/// Deliberately separate from OrderService: Delivery and Payments depend
/// on this seam, while OrderService composes Delivery/Payments state, so
/// putting the raiser on OrderService closes a DI cycle
/// (Store -> Delivery -> Payments -> Orders -> Store) that recurses
/// forever when the host resolves the graph. This narrow class needs
/// only the Orders DbContext and clock, mirroring the order-facts
/// readers. Trusted internal seam — the caller module already
/// authorized its own act; here we only verify tenant ownership of the
/// order. Best-effort by contract: a missing order is a no-op, never an
/// exception into Delivery/Payments.
/// </summary>
public sealed class OrderNotificationRaiser : IOrderNotificationRaiser
{
    private readonly OrdersDbContext _db;
    private readonly TimeProvider _time;

    public OrderNotificationRaiser(OrdersDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task RaiseOrderNotificationAsync(Guid tenantId, Guid orderId,
        OrderNotificationKind kind, CancellationToken ct = default)
    {
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == orderId && x.TenantId == tenantId, ct);
        if (order is null) return;
        OrderNotificationStaging.Stage(
            _db, order, kind, _time.GetUtcNow().UtcDateTime);
        await _db.SaveChangesAsync(ct);
    }
}
