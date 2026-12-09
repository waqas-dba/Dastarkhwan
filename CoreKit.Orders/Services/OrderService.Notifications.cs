using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

public sealed partial class OrderService
{
    // The staff order-notification inbox (D-119, F3 — PRD §14): the Orders
    // mirror of Subscription's TenantAlert inbox (D-044), shape for shape.
    // Notifications are STAGED inside the raising transaction — placement
    // for NewOrder (in CreateOrderAsync), the cancel transition's save for
    // OrderCancelled (in TransitionAsync) — so a notification can never be
    // visible for a rolled-back order event. In-portal only (PRD §14's
    // "initial: in-app indicators"): no outbox, no sender; real-time push
    // and WhatsApp delivery are deferred (D-119). Every read stays inside
    // the tenant query filter, and a notification id belonging to another
    // tenant resolves to nothing — the module's not-found behaviour for
    // cross-tenant ids.

    /// <summary>Stages one notification row for the order's current facts.
    /// Called inside the placement/cancel transaction, before its save, so
    /// the row commits with the event it reports. The facts are snapshots:
    /// a later order edit never rewrites the notification.</summary>
    private void StageNotification(Order order, OrderNotificationKind kind)
    {
        _db.OrderNotifications.Add(new OrderNotification
        {
            Id = Guid.NewGuid(),
            TenantId = order.TenantId,
            Kind = kind,
            OrderId = order.Id,
            OrderNumber = order.OrderNumber,
            BranchId = order.BranchId,
            Channel = order.Channel,
            OrderType = order.OrderType,
            Total = order.Total,
            Currency = order.Currency,
            // D-126 (B-15): the duplicate flag rides the notification.
            IsPossibleDuplicate = order.IsPossibleDuplicate,
            CreatedAtUtc = UtcNow,
            ReadAtUtc = null,
        });
    }

    public async Task<OrdersPage<OrderNotificationDto>> ListOrderNotificationsAsync(
        int page, int pageSize, Guid? branchId = null, CancellationToken ct = default)
    {
        if (!await GuardListAsync(OrdersPermissionNames.View, ct) || CurrentTenantId is null)
            return new OrdersPage<OrderNotificationDto>(Array.Empty<OrderNotificationDto>(), 1, 0, 0);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = _db.OrderNotifications.AsNoTracking().AsQueryable();
        if (branchId is { } bid) query = query.Where(x => x.BranchId == bid);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new OrdersPage<OrderNotificationDto>(
            rows.Select(ToNotificationDto).ToArray(), page, pageSize, total);
    }

    public async Task<OrdersResult<int>> GetUnreadNotificationCountAsync(CancellationToken ct = default)
    {
        if (await GuardAsync<int>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        // The tenant query filter scopes the count; with no resolved tenant
        // it matches nothing (fail closed), exactly like the list.
        var count = await _db.OrderNotifications.AsNoTracking()
            .CountAsync(x => x.ReadAtUtc == null, ct);
        return OrdersResult<int>.Success(count);
    }

    public async Task<OrdersResult<OrderNotificationDto>> MarkOrderNotificationReadAsync(
        Guid notificationId, CancellationToken ct = default)
    {
        if (await GuardAsync<OrderNotificationDto>(OrdersPermissionNames.View, fresh: false, ct) is { } guard)
            return guard;
        var row = await _db.OrderNotifications
            .FirstOrDefaultAsync(x => x.Id == notificationId, ct);
        if (row is null)
            return Fail<OrderNotificationDto>(NotFoundCode, "The notification was not found.", 404);
        if (row.ReadAtUtc is null)
        {
            // Idempotent: re-marking an already-read notification changes
            // nothing (the Subscription inbox precedent).
            row.ReadAtUtc = UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        return OrdersResult<OrderNotificationDto>.Success(ToNotificationDto(row));
    }

    private static OrderNotificationDto ToNotificationDto(OrderNotification row)
        => new(row.Id, row.Kind, row.OrderId, row.OrderNumber, row.BranchId, row.Channel,
            row.OrderType, row.Total, row.Currency, row.CreatedAtUtc,
            row.ReadAtUtc is not null, row.ReadAtUtc, row.IsPossibleDuplicate);
}
