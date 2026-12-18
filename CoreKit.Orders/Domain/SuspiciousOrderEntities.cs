using CoreKit.Orders.Contracts;

namespace CoreKit.Orders.Domain;

/// <summary>
/// One recorded suspicious-order check (MVP-04): append-only audit of who
/// checked a flagged order, when, the plain outcome and an optional note.
/// The existence of a row clears the order from the Needs-check queue;
/// rows are never edited or deleted, so reviewed flags remain on the
/// order detail history. Recording a check never changes order status —
/// accept/cancel stays on the normal path. Tenant-direct like the order
/// itself (fail-closed filter in the DbContext).
/// </summary>
public sealed class OrderSuspiciousReview
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OrderId { get; set; }
    public SuspiciousReviewOutcome Outcome { get; set; }
    public string? Note { get; set; }
    public Guid? ActorUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
