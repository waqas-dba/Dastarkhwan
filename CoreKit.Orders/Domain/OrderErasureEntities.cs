namespace CoreKit.Orders.Domain;

/// <summary>
/// The audit record of one platform-triggered tenant data erasure (B-21(a),
/// D-128): who executed it, for which tenant, how many orders and table
/// sessions were anonymised, the operator's stated reason, and when. Written
/// in the SAME transaction as the anonymisation — an erasure without its
/// audit row does not commit. The row itself carries no personal data (counts
/// and ids only), so the audit trail survives the erasure it records.
/// Tenant-direct (classification (a)): the tenant query filter and the RLS
/// tenant_isolation policy apply like the order root.
/// </summary>
public sealed class OrderDataErasureLog
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    /// <summary>The platform actor who executed the erasure (null only for a
    /// trusted system-call execution).</summary>
    public Guid? ActorUserId { get; set; }
    public int OrdersAnonymised { get; set; }
    public int TableSessionsAnonymised { get; set; }
    public string? Reason { get; set; }
    public DateTime ErasedAtUtc { get; set; }
}
