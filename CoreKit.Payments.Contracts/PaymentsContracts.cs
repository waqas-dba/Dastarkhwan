namespace CoreKit.Payments.Contracts;

/// <summary>D-149: Payments owns the customer cash-on-delivery lifecycle
/// for DELIVERY orders only. There is no online payment anywhere in
/// Dastarkhwan; takeaway/walk-in/dine-in settle at the counter through the
/// existing Orders payment-recording path. Subscription billing is a
/// different money flow (platform to tenant) and stays in Subscription.</summary>
/// <summary>MVP-15: staff-inbox raise seam (COD collection failed).
/// Optional; absent = no inbox row, the COD act never depends on it.
/// Hardening (2026-12-21): episodeStartedAtUtc is the fail
/// transition's timestamp; the raise is dedupe-keyed to that
/// episode, and Payments re-raises from the already-Failed path so
/// a lost first raise is recovered by any repeat-fail call instead
/// of being permanently unrecoverable.</summary>
public interface IPaymentsNotificationPort
{
    Task CodFailedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default,
        DateTime? episodeStartedAtUtc = null);
}

public enum CodPaymentStatus { Pending = 0, Collected = 1, Failed = 2, Cancelled = 3 }

public static class PaymentsPermissionNames
{
    public const string View = "orders.view";
    public const string Collect = "payments.confirm";
}

public sealed record CodPaymentDto(Guid Id, Guid OrderId, Guid BranchId,
    CodPaymentStatus Status, decimal ExpectedAmount, decimal? CollectedAmount,
    string Currency, Guid? CollectedByUserId, DateTime? CollectedAtUtc,
    string? FailureReason, DateTime CreatedAtUtc, DateTime? UpdatedAtUtc,
    Guid ConcurrencyStamp, bool IsSynthetic = false);

public sealed record CollectCodRequest(decimal Amount, string IdempotencyKey,
    Guid? ExpectedConcurrencyStamp = null, string? Reference = null);

public sealed record FailCodRequest(string Reason,
    Guid? ExpectedConcurrencyStamp = null);

/// <summary>Review R3 (M-2): bounded COD list with truncation signal.
/// Active rows oldest-first (board-aligned), then terminal newest-first.
/// ExpectedAmount on a Pending/Failed row is the current outstanding, so
/// expected-collected is the true due.</summary>
public sealed record CodListPageDto(IReadOnlyList<CodPaymentDto> Items,
    int Total, bool Truncated);

public sealed record PaymentsFailure(string Code, string Message, int HttpStatus);

public sealed class PaymentsResult<T>
{
    private PaymentsResult(T? value, PaymentsFailure? failure) { Value = value; Failure = failure; }
    public bool IsSuccess => Failure is null;
    public T? Value { get; }
    public PaymentsFailure? Failure { get; }
    public static PaymentsResult<T> Success(T value) => new(value, null);
    public static PaymentsResult<T> Fail(string code, string message, int httpStatus = 400)
        => new(default, new PaymentsFailure(code, message, httpStatus));
}

/// <summary>Order facts Payments needs, as stored names so Payments takes
/// no Orders.Contracts reference (the Delivery port pattern).</summary>
public sealed record PaymentsOrderFactsDto(Guid OrderId, Guid TenantId, Guid BranchId,
    string OrderNumber, string OrderType, string OrderStatus, string PaymentStatus,
    decimal Total, decimal AmountPaid, decimal AmountRefunded, string Currency,
    string? PaymentIntent)
{
    public decimal Outstanding => Total - (AmountPaid - AmountRefunded);
}

public sealed record PaymentsOrderCollectionResult(bool IsSuccess, string? Code,
    string? Message, int HttpStatus, decimal OutstandingAfter);

/// <summary>Implemented in Integration over Orders contracts. Recording a
/// collection appends the ONE money-ledger row in Orders
/// (ORD_OrderPayments) and moves the order's PaymentStatus; Payments never
/// keeps a second independent ledger for the same cash.</summary>
public interface IPaymentsOrderPort
{
    Task<PaymentsOrderFactsDto?> GetOrderAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);
    Task<PaymentsOrderCollectionResult> RecordCollectionAsync(Guid tenantId, Guid orderId,
        Guid actorUserId, decimal amount, string idempotencyKey, string? reference,
        CancellationToken ct = default);
}

public interface IPaymentsPermissionChecker
{
    Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default);
    Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default);
}

public interface IPaymentsTenantStatusChecker
{
    Task<bool> IsActiveAsync(Guid tenantId, CancellationToken ct = default);
}

public interface IPaymentsService
{
    /// <summary>Staff COD read (orders.view). A delivery order whose COD
    /// row has not been created yet answers a synthetic Pending DTO
    /// (IsSynthetic=true, empty stamp) rather than 404 — the row heals on
    /// ensure/collect. Non-delivery orders answer payments.not_cod.</summary>
    Task<PaymentsResult<CodPaymentDto>> GetCodAsync(Guid orderId, CancellationToken ct = default);

    /// <summary>Staff ensure (fresh orders.view): idempotently create the
    /// COD row for a delivery order; zero-total/already-paid orders
    /// materialise/heal as Collected, cancelled unpaid as Cancelled.</summary>
    Task<PaymentsResult<CodPaymentDto>> EnsureCodAsync(Guid orderId, CancellationToken ct = default);

    /// <summary>Collect the exact outstanding cash (fresh
    /// payments.confirm). Idempotent per (tenant, idempotency key):
    /// same key + same details replays, different details conflict.</summary>
    Task<PaymentsResult<CodPaymentDto>> CollectAsync(Guid orderId, CollectCodRequest request, CancellationToken ct = default);

    /// <summary>Mark collection failed with a reason (fresh
    /// payments.confirm); a failed COD can still be collected later.</summary>
    Task<PaymentsResult<CodPaymentDto>> FailAsync(Guid orderId, FailCodRequest request, CancellationToken ct = default);

    /// <summary>Staff COD list (orders.view), bounded; see ListCodPageAsync
    /// for ordering and the truncation signal.</summary>
    Task<PaymentsResult<IReadOnlyList<CodPaymentDto>>> ListCodAsync(Guid? branchId, CodPaymentStatus? status, CancellationToken ct = default);

    Task<PaymentsResult<CodListPageDto>> ListCodPageAsync(Guid? branchId, CodPaymentStatus? status, CancellationToken ct = default);

    /// <summary>Trusted system ensure at placement/replay/heal. Explicit
    /// tenant; idempotent; never throws for a duplicate.</summary>
    Task EnsureCodForOrderAsync(Guid tenantId, Guid orderId, Guid branchId,
        decimal expectedAmount, string currency, CancellationToken ct = default);

    /// <summary>Trusted system hook: order cancelled/rejected voids a
    /// Pending/Failed COD row. A Collected row is voided only when a
    /// refund left money outstanding (L4 F-1); a net-paid Collected row
    /// is untouched (the Orders refund gate runs before a cancel).</summary>
    Task OnOrderCancelledAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);

    /// <summary>Trusted system hook (L4 F-1): a refund was recorded
    /// against a delivery order. A Collected row with money outstanding
    /// again reopens to Pending (due again, re-collectable under a NEW
    /// idempotency key); a refund that leaves the order net-paid, and a
    /// Pending/Failed row, are untouched. Idempotent. The same
    /// reconciliation also runs on the gate/collect/ensure paths, so a
    /// missed hook heals instead of stranding the row Collected.</summary>
    Task OnOrderRefundedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);

    /// <summary>Completion guard fact: true only when the order is
    /// net-paid (outstanding &lt;= 0 — zero-total and crash-heal cases,
    /// review H-3). A Collected row with outstanding &gt; 0 is a refunded
    /// collection (L4 F-1): it reopens and answers false, never a
    /// short-circuit true.</summary>
    Task<bool> IsCollectedAsync(Guid tenantId, Guid orderId, CancellationToken ct = default);
}

/// <summary>Audit F-04 tenant-delete purge. COD rows and their history are
/// deleted with the tenant's orders; audit logs are retained.</summary>
public interface ITenantDataPurge
{
    Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default);
}
