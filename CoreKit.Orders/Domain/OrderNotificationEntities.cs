using CoreKit.Orders.Contracts;

namespace CoreKit.Orders.Domain;

/// <summary>
/// One staff order notification (D-119, F3 — PRD §14): the Orders mirror of
/// Subscription's TenantAlert (D-044), persisted INSIDE the transaction that
/// raises it — the placement transaction for NewOrder, the cancel
/// transition's save for OrderCancelled — so a notification can never be
/// visible for a rolled-back order event. In-portal only: there is no
/// sender, no outbox and no message text (the client renders from Kind +
/// facts, PRD §17); real-time push and WhatsApp delivery are deferred
/// (D-119). The facts are snapshots frozen at creation — a later order
/// edit never rewrites the notification (the TenantAlert rule). ReadAtUtc
/// is set when a staff member marks the notification read.
/// </summary>
public sealed class OrderNotification
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public OrderNotificationKind Kind { get; set; }
    public Guid OrderId { get; set; }
    public string OrderNumber { get; set; } = null!;
    public Guid BranchId { get; set; }
    public OrderChannel Channel { get; set; }
    public OrderType OrderType { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = "PKR";
    /// <summary>The placed order's soft-duplicate flag (D-126, B-15),
    /// snapshotted at staging like every fact here: a NewOrder notification
    /// for a possible duplicate carries the flag so staff see it in the
    /// inbox without opening the order.</summary>
    public bool IsPossibleDuplicate { get; set; }
    /// <summary>The order's table-name snapshot (2026-12-16),
    /// frozen at staging like every fact here. Null on non-dine-in
    /// and pre-snapshot notifications (DTO fallback via the order).</summary>
    public string? TableNameSnapshot { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    /// <summary>Legacy tenant-wide read stamp (D-119). Superseded by the
    /// per-user reads table (D-124, B-06): no longer written or read by the
    /// service — read state is computed per caller from
    /// ORD_OrderNotificationReads. Kept on the row so the D-119 schema is
    /// not rewritten; a future cleanup may drop it.</summary>
    public DateTime? ReadAtUtc { get; set; }
}

/// <summary>
/// One staff member's read of one notification (D-124, B-06): read state
/// is PERSONAL — one staff member marking a notification read must not
/// clear the unread badge for every other staff member (the B-06 break).
/// The row's existence IS the read state; ReadAtUtc is when THIS user
/// read it. The composite key (NotificationId, UserId) makes marking read
/// naturally idempotent — a second mark finds the row and changes nothing.
/// Child row (no TenantId, no tenant filter of its own): reached through
/// the tenant-filtered notification, the grandchild discipline; its RLS
/// policy is the EXISTS-over-parent template over ORD_OrderNotifications.
/// </summary>
public sealed class OrderNotificationRead
{
    public Guid NotificationId { get; set; }
    public Guid UserId { get; set; }
    public DateTime ReadAtUtc { get; set; }
    public OrderNotification Notification { get; set; } = null!;
}
