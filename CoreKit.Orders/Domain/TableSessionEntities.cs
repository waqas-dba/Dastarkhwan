using CoreKit.Orders.Contracts;

namespace CoreKit.Orders.Domain;

/// <summary>
/// One dine-in table session (D-121, F5): the ordering state for one table's
/// sitting — Open → BillRequested → Closed, or Cancelled for a session that
/// never carried a live order. Sessions live in ORDERS, not Store: Store's
/// BranchTable carries no occupancy or reservation state and never will —
/// that is the Order module's domain (the Store entity's own words). A
/// session's entire content is its orders (ORD_Orders rows carrying this
/// session's id); StoreId/BranchId/TableId are plain values (the
/// Order.StoreId/BranchId precedent — no cross-schema FK), and the table's
/// identity is verified for the customer path through Store's
/// ITableContextResolver, never by reading Store's tables.
///
/// At most one LIVE session (Open or BillRequested) exists per table at a
/// time, enforced by the partial unique index in OrdersDbContext with the
/// service pre-check answering the friendly orders.session_already_open.
/// </summary>
public sealed class TableSession
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public Guid BranchId { get; set; }
    public Guid TableId { get; set; }
    /// <summary>Table name as it was when the session opened
    /// (2026-12-16) — a mid-sitting rename never rewrites the
    /// session. Null on pre-snapshot sessions (DTO fallback: live).</summary>
    public string? TableNameSnapshot { get; set; }
    public TableSessionStatus Status { get; set; } = TableSessionStatus.Open;
    /// <summary>The staff member serving this table, when named at open;
    /// validated as a tenant member through the F4 membership port.</summary>
    public Guid? WaiterUserId { get; set; }
    /// <summary>The staff member who opened the session; null when a
    /// guest scan opened it in scan_and_order mode (E-01 — this null
    /// is the opener kind, staff vs guest).</summary>
    public Guid? OpenedByUserId { get; set; }
    /// <summary>The sitting party's name, when staff recorded it; the
    /// default customer name for the session's orders.</summary>
    public string? CustomerName { get; set; }
    /// <summary>Normalized E.164 via OrdersPhone, like order phones; the
    /// default customer phone for the session's orders.</summary>
    public string? CustomerPhone { get; set; }
    public DateTime OpenedAtUtc { get; set; }
    public DateTime? BillRequestedAtUtc { get; set; }
    public DateTime? ClosedAtUtc { get; set; }
    /// <summary>Which staff member closed the session (the module's audit
    /// discipline: who + when on every staff action).</summary>
    public Guid? ClosedByUserId { get; set; }
    /// <summary>Why a session was cancelled; required on the cancel path.</summary>
    public string? CancelReason { get; set; }
    /// <summary>When this session expires (D-126, B-14): set at open from
    /// the branch's configured session lifetime (Store settings, default
    /// 12h) and snapshotted — a later settings change never moves a live
    /// session. Null on sessions opened before the field existed (no
    /// expiry). Expiry is LAZY: nothing sweeps in the background; the next
    /// touch evaluates it — empty/settled sittings auto-cancel with the
    /// system reason, live/unpaid sittings move to BillRequested for
    /// staff to settle (Q-06; see OrderService.TableSessions).</summary>
    public DateTime? ExpiresAtUtc { get; set; }
    /// <summary>When the current waiter assignment was made (D-126, B-13 —
    /// the rider-assignment audit pattern from D-120).</summary>
    public DateTime? WaiterAssignedAtUtc { get; set; }
    /// <summary>Which staff member made the current waiter assignment.</summary>
    public Guid? WaiterAssignedByUserId { get; set; }
    /// <summary>Move-bill audit (2027-01-02): the last table move's
    /// from-table id/name, instant and actor — the waiter-assignment
    /// audit pattern. Null when the session never moved. Orders on
    /// the bill keep their as-sold table snapshot; only the session
    /// (and therefore the guest screen / future orders) moves.</summary>
    public Guid? LastMovedFromTableId { get; set; }
    public string? LastMovedFromTableName { get; set; }
    public DateTime? LastMovedAtUtc { get; set; }
    public Guid? LastMovedByUserId { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
}
