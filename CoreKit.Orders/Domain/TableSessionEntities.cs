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
    public TableSessionStatus Status { get; set; } = TableSessionStatus.Open;
    /// <summary>The staff member serving this table, when named at open;
    /// validated as a tenant member through the F4 membership port.</summary>
    public Guid? WaiterUserId { get; set; }
    /// <summary>The staff member who opened the session; never null on the
    /// staff path — the only path that opens sessions (the PRD §6
    /// waiter-activation control).</summary>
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
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
}
