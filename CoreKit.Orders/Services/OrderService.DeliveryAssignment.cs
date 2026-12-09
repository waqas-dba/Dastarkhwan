using CoreKit.Orders.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// Rider assignment (D-120, F4 — PRD §2.6): the delivery-completion half of
/// the Orders service, in its own partial file following the
/// OrderService.Notifications precedent. Assignment is a staff write under
/// orders.update (fresh-checked in-layer like every write), re-assignable
/// while the order is non-terminal, and records the rider, the timestamp
/// and the assigning actor on the order itself — the module's audit
/// discipline (who + when on every staff action).
///
/// Deliberately NOT here: any gate on fulfillment. AdvanceFulfillmentAsync
/// is never blocked on an unassigned rider — the owner often delivers
/// personally, and PRD §2.6 requires the assignment capability, not a hard
/// gate (recorded in D-120).
/// </summary>
public sealed partial class OrderService
{
    public async Task<OrdersResult<OrderDetailDto>> AssignRiderAsync(
        Guid orderId, AssignOrderRiderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await GuardAsync<OrderDetailDto>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        var order = await LoadTrackedOrNullAsync(orderId, tracking: true, ct);
        if (order is null) return Fail<OrderDetailDto>(NotFoundCode, NotFoundMessage, 404);
        if (await GuardTenantActiveAsync<OrderDetailDto>(order.TenantId, ct) is { } suspended) return suspended;

        // Only a Delivery order has a rider to assign.
        if (order.OrderType != OrderType.Delivery)
            return Fail<OrderDetailDto>("orders.validation",
                "Only a delivery order can be assigned a rider.", 400);
        // Assignment is a live-order operation: a terminal order (Completed /
        // Rejected / Cancelled) or one already Delivered can no longer gain
        // or change a rider — the delivery it describes is finished history.
        if (order.OrderStatus is OrderStatus.Completed or OrderStatus.Rejected or OrderStatus.Cancelled
            || order.FulfillmentStatus == FulfillmentStatus.Delivered)
            return Fail<OrderDetailDto>("orders.invalid_transition",
                "A rider cannot be assigned to an order that is already finished.", 409);

        // Membership (not role) validation through the Orders port: Tenant is
        // the membership authority, bridged in Integration over
        // ITenantMembershipReader.FindFreshAsync. A non-member, a member of
        // ANOTHER tenant, and an unanswerable check all answer the same
        // orders.rider_not_member — fail closed, no oracle about which.
        if (request.RiderUserId is { } riderId)
        {
            bool isMember;
            try { isMember = await _membership.IsTenantMemberAsync(order.TenantId, riderId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { isMember = false; }
            if (!isMember)
                return Fail<OrderDetailDto>("orders.rider_not_member",
                    "The assigned rider is not a member of this tenant's staff.", 400);
        }

        // A null RiderUserId unassigns: rider, stamp and assigning actor all
        // clear together, so the row never shows a stale half-assignment.
        order.AssignedRiderUserId = request.RiderUserId;
        order.AssignedRiderAtUtc = request.RiderUserId is null ? null : UtcNow;
        order.AssignedRiderByUserId = request.RiderUserId is null ? null : ActorId;
        order.UpdatedAtUtc = UtcNow;
        order.ConcurrencyStamp = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail<OrderDetailDto>("orders.concurrency_conflict",
                "The order was changed by someone else; reload and retry.", 409);
        }
        return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(order.Id, ct));
    }
}
