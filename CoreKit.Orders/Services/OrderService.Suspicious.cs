using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// MVP-04 lightweight suspicious-order review queue. Flagging happens at
/// placement (OrderService creation funnel); this partial owns recording
/// the staff check. A check NEVER changes order status and flagging never
/// refuses placement — the queue is advice for a human, not auto-fraud.
/// </summary>
public sealed partial class OrderService : ISuspiciousOrderReviewService
{
    /// <summary>Reason codes for one order, oldest contract first: the
    /// frozen placement codes, with the legacy duplicate flag honoured
    /// for orders placed before reasons existed.</summary>
    internal static IReadOnlyList<string> ParseSuspiciousReasons(Order order)
    {
        if (!string.IsNullOrWhiteSpace(order.SuspiciousReasons))
            return order.SuspiciousReasons.Split(',', StringSplitOptions.RemoveEmptyEntries
                | StringSplitOptions.TrimEntries);
        return order.IsPossibleDuplicate
            ? new[] { SuspiciousOrderReasons.Duplicate }
            : Array.Empty<string>();
    }

    internal static bool IsTerminalForSuspiciousQueue(OrderStatus status)
        => status is OrderStatus.Completed or OrderStatus.Rejected or OrderStatus.Cancelled;

    /// <summary>Detail legs: reasons, queue state and the full check
    /// history (oldest first). Unflagged orders skip the review read.</summary>
    internal async Task<(IReadOnlyList<string>? Reasons, bool NeedsCheck,
        IReadOnlyList<SuspiciousReviewDto>? Reviews)> SuspiciousDetailLegsAsync(
        Order order, CancellationToken ct)
    {
        var reasons = ParseSuspiciousReasons(order);
        if (reasons.Count == 0) return (null, false, null);
        var reviews = await _db.SuspiciousReviews.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.TenantId == order.TenantId && r.OrderId == order.Id)
            .OrderBy(r => r.CreatedAtUtc).ThenBy(r => r.Id)
            .Select(r => new SuspiciousReviewDto(r.Id, r.Outcome, r.Note, r.ActorUserId, r.CreatedAtUtc))
            .ToListAsync(ct);
        return (reasons,
            reviews.Count == 0 && !IsTerminalForSuspiciousQueue(order.OrderStatus),
            reviews);
    }

    public async Task<OrdersResult<OrderDetailDto>> ReviewSuspiciousOrderAsync(
        Guid orderId, ReviewSuspiciousOrderRequest request, CancellationToken ct = default)
    {
        if (await GuardAsync<OrderDetailDto>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        if (request is null || !Enum.IsDefined(request.Outcome))
            return Fail<OrderDetailDto>("orders.validation",
                "Choose what you found: genuine, cancelled as duplicate, or customer contacted.", 400);
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is { Length: > 500 })
            return Fail<OrderDetailDto>("orders.validation", "The note is too long (500 characters at most).", 400);
        var order = await LoadTrackedOrNullAsync(orderId, tracking: false, ct);
        if (order is null)
            return Fail<OrderDetailDto>(NotFoundCode, NotFoundMessage, 404);
        if (await GuardBranchAsync<OrderDetailDto>(order.BranchId, OrdersPermissionNames.Update, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        if (ParseSuspiciousReasons(order).Count == 0)
            return Fail<OrderDetailDto>("orders.not_flagged",
                "This order was not flagged for a check, so there is nothing to record.", 409);
        // Append-only audit row; order status is deliberately untouched.
        _db.SuspiciousReviews.Add(new OrderSuspiciousReview
        {
            Id = Guid.NewGuid(),
            TenantId = order.TenantId,
            OrderId = order.Id,
            Outcome = request.Outcome,
            Note = note,
            ActorUserId = ActorId,
            CreatedAtUtc = UtcNow,
        });
        // Touch the order so the 5s changes feed carries the queue
        // clearing to other staff screens (status itself unchanged).
        var tracked = await _db.Orders.FirstAsync(x => x.Id == order.Id, ct);
        tracked.UpdatedAtUtc = UtcNow;
        tracked.ConcurrencyStamp = Guid.NewGuid();
        await _db.SaveChangesAsync(ct);
        return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(order.Id, ct));
    }
}
