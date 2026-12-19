using CoreKit.Payments.Contracts;

namespace CoreKit.Payments.Domain;

/// <summary>One COD obligation for one delivery order (D-149). Exactly one
/// row per order; ExpectedAmount is the order total snapshot at creation
/// and is refreshed from order facts before collection if the order total
/// was corrected before dispatch. The cash itself is ledgered once in
/// Orders; this row is the collection lifecycle/audit record.</summary>
public sealed class CodPayment
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OrderId { get; set; }
    public Guid BranchId { get; set; }
    public CodPaymentStatus Status { get; set; } = CodPaymentStatus.Pending;
    public decimal ExpectedAmount { get; set; }
    public decimal? CollectedAmount { get; set; }
    public string Currency { get; set; } = "PKR";
    public string? CollectIdempotencyKey { get; set; }
    // P1 payload binding: SHA-256 of the canonical collection payload
    // (tenant, order, amount, reference) stored beside the key. Null on
    // rows collected before the binding shipped (legacy field compare).
    public string? CollectIdempotencyFingerprint { get; set; }
    public string? CollectReference { get; set; }
    public Guid? CollectedByUserId { get; set; }
    public DateTime? CollectedAtUtc { get; set; }
    public string? FailureReason { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<CodPaymentHistory> History { get; set; } = new List<CodPaymentHistory>();
}

public sealed class CodPaymentHistory
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid CodPaymentId { get; set; }
    public Guid OrderId { get; set; }
    public CodPaymentStatus? FromStatus { get; set; }
    public CodPaymentStatus ToStatus { get; set; }
    public decimal? Amount { get; set; }
    public string? Reason { get; set; }
    public Guid? ActorUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public CodPayment CodPayment { get; set; } = null!;
}

public sealed class PaymentsAuditLog
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? BranchId { get; set; }
    public string Operation { get; set; } = null!;
    public string EntityType { get; set; } = null!;
    public string EntityId { get; set; } = null!;
    public Guid? ActorId { get; set; }
    public string? Reason { get; set; }
    public DateTime OccurredAtUtc { get; set; }
}
