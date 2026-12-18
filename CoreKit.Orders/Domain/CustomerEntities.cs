namespace CoreKit.Orders.Domain;

/// <summary>
/// One repeat customer of one tenant, keyed by normalized phone
/// (OrdersPhone) — customer management (A-01, D-131; PRD §7).
/// Auto-derived from orders at placement — NOT an account: no
/// credentials, no customer login, no public surface; guest checkout is
/// unchanged. The record is a staff-side operational record: DisplayName
/// is a derived fact (the name on the customer's most recent order,
/// refreshed at placement); Notes/Preferences are the staff-owned
/// fields. Classification (a) tenant-direct WITH the fail-closed query
/// filter (the ORD_Orders pattern).
/// </summary>
public sealed class Customer
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    /// <summary>Normalized E.164 (+92…) via OrdersPhone — the identity
    /// of the record. UNIQUE (TenantId, NormalizedPhone).</summary>
    public string NormalizedPhone { get; set; } = null!;
    /// <summary>The name on the customer's most recent order.</summary>
    public string DisplayName { get; set; } = null!;
    /// <summary>Staff-owned free text (≤1000): anything staff need to
    /// remember about this customer. Never customer-visible.</summary>
    public string? Notes { get; set; }
    /// <summary>Staff-owned free text (≤1000): preferences ("less
    /// spicy", "call on arrival"). Never customer-visible.</summary>
    public string? Preferences { get; set; }
    /// <summary>Maintained at placement (in the placement transaction);
    /// counts every non-replay placement for this phone.</summary>
    public int OrderCount { get; set; }
    public DateTime FirstOrderAtUtc { get; set; }
    public DateTime LastOrderAtUtc { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public ICollection<CustomerAddress> Addresses { get; set; } = new List<CustomerAddress>();
}

/// <summary>
/// One saved address in a customer's book (A-01, D-131). Seeded from
/// delivery-order addresses at placement (deduplicated, auto-capture
/// capped at 10 per customer) and fully staff-editable. Classification
/// (b) child via parent: reached through the tenant-filtered customer.
/// </summary>
public sealed class CustomerAddress
{
    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public string AddressText { get; set; } = null!;        // ≤1000
    public string? DeliveryInstructions { get; set; }       // ≤1000
    public bool IsDefault { get; set; }
    /// <summary>MVP-10: map pin saved with the address (from the delivery
    /// order that captured it, or set by staff). Null = no pin known.</summary>
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public DateTime LastUsedAtUtc { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Customer Customer { get; set; } = null!;
}
