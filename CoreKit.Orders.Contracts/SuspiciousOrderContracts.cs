namespace CoreKit.Orders.Contracts;

/// <summary>
/// MVP-04 lightweight suspicious-order review queue. Flagging is advisory
/// only: a flagged order is placed normally and is NEVER auto-rejected,
/// auto-cancelled or held by the system — a staff member records one of
/// the plain outcomes below and the order continues on the normal
/// accept/cancel path. Reason codes are stable wire values; clients show
/// plain words, never the code.
/// </summary>
public static class SuspiciousOrderReasons
{
    /// <summary>Same branch + phone + line set as a live order minutes ago.</summary>
    public const string Duplicate = "duplicate";
    /// <summary>Total item quantity at/above the configured threshold.</summary>
    public const string ExcessiveQuantity = "excessive_quantity";
    /// <summary>Order total at/above the configured threshold.</summary>
    public const string ExcessiveTotal = "excessive_total";
}

/// <summary>The one-tap review outcomes (MVP-04). Recording one clears the
/// order from the Needs-check queue; it never changes order status.</summary>
public enum SuspiciousReviewOutcome
{
    /// <summary>"Genuine — cook it": staff checked, order is real.</summary>
    Genuine,
    /// <summary>"Cancelled as duplicate": staff will cancel via the normal
    /// cancel path; this outcome only records the check.</summary>
    CancelledAsDuplicate,
    /// <summary>"Customer contacted": staff spoke to the customer.</summary>
    CustomerContacted,
}

/// <summary>One recorded suspicious-order check (append-only audit row):
/// who checked, when, the outcome and an optional note. Reviewed flags
/// stay visible on the order detail history through these rows.</summary>
public sealed record SuspiciousReviewDto(
    Guid Id, SuspiciousReviewOutcome Outcome, string? Note,
    Guid? ActorUserId, DateTime CreatedAtUtc);

/// <summary>Record a check outcome. Note is optional (max 500 chars).</summary>
public sealed record ReviewSuspiciousOrderRequest(
    SuspiciousReviewOutcome Outcome, string? Note = null);

/// <summary>
/// The suspicious-order surface on the same scoped OrderService.
/// NeedsCheck on <see cref="OrderListQuery"/> filters the queue; the
/// counts DTO carries the queue size for the dashboard.
/// </summary>
public interface ISuspiciousOrderReviewService
{
    /// <summary>Records a review outcome (orders.update, branch-scoped).
    /// Refused when the order carries no suspicious flag; a second review
    /// is allowed and appends another audit row (queue stays clear).
    /// Never changes order status.</summary>
    Task<OrdersResult<OrderDetailDto>> ReviewSuspiciousOrderAsync(
        Guid orderId, ReviewSuspiciousOrderRequest request, CancellationToken ct = default);
}
