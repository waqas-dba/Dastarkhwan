namespace CoreKit.Orders.Contracts;

/// <summary>
/// BILL-04 (D-174) commission order facts: the authoritative facts
/// Subscription's accrual consumes, read through this trusted
/// reader by the Integration adapter (Subscription never references
/// Orders contracts). CompletedAtUtc is the ORD_OrderStatusHistory
/// ToStatus=Completed instant — Orders has no CompletedAtUtc
/// column; the history row is the durable completion record.
/// Channel/OrderType travel as the Orders enum vocabulary strings
/// the accrual snapshots. No customer PII: order number + money +
/// scope only.
/// </summary>
public sealed record OrderCommissionFactsDto(Guid OrderId, Guid TenantId, Guid StoreId,
    Guid BranchId, string OrderNumber, string Channel, string OrderType,
    decimal Total, string Currency, DateTime? CompletedAtUtc);

/// <summary>
/// Trusted commission facts reader (system/platform caller only:
/// reads across tenants by explicit id/keyset, so the caller must
/// already be authorized — the Integration adapter enters RLS
/// system scope). Get returns null for an unknown order; a known
/// order that has not completed returns CompletedAtUtc null.
/// ListCompleted is the reconciliation sweep stream: completion
/// history rows at or after fromUtc, keyset after
/// (afterCompletedAtUtc, afterOrderId) when both are supplied,
/// ordered by (CompletedAtUtc, OrderId), at most take HISTORY rows.
/// </summary>
public interface IOrderCommissionFactsReader
{
    Task<OrderCommissionFactsDto?> GetCommissionFactsAsync(
        Guid orderId, CancellationToken ct = default);
    Task<OrderCommissionFactsPageDto> ListCompletedCommissionFactsAsync(
        DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
        CancellationToken ct = default);
    /// <summary>BILL-06 pre-statement drain leg: one tenant's
    /// completions in [fromUtc, toUtcExclusive), same keyset
    /// discipline, looped to exhaustion before claiming.</summary>
    Task<OrderCommissionFactsPageDto> ListCompletedCommissionFactsForTenantAsync(
        Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
        DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
        CancellationToken ct = default);
}

/// <summary>One sweep-stream page: facts for history rows whose
/// order still exists, plus the last HISTORY position examined
/// (purged orders included) and the raw history count, so the
/// sweep cursor advances past purged completions instead of
/// stalling on a page head that returns no facts.</summary>
public sealed record OrderCommissionFactsPageDto(IReadOnlyList<OrderCommissionFactsDto> Rows,
    DateTime? LastCompletedAtUtc, Guid? LastOrderId, int HistoryCount);

/// <summary>
/// Post-commit order-completion notification port (BILL-02 §4.1),
/// implemented in Integration over Subscription's accrual
/// processor. Called non-fatally from TransitionAsync after the
/// completion commit: hook failure never blocks or rolls back the
/// order — the reconciliation sweep over completion history is the
/// correctness leg, this hook is only latency. Exactly-once lives
/// in Subscription's unique constraints, not delivery guarantees,
/// so duplicate delivery is harmless.
/// </summary>
public interface IOrderCompletionNotifier
{
    Task OnOrderCompletedAsync(Guid tenantId, Guid orderId, DateTime completedAtUtc,
        CancellationToken ct = default);
}

/// <summary>
/// BILL-05 commission refund fact: one append-only refund payment
/// row (Status=Refunded, D-115) plus the order facts Subscription's
/// terminal classification needs. CumulativeRefunded is the
/// order's AmountRefunded at read time — the reversal target
/// reads the cumulative total at processing time (BILL-02 §6.1),
/// never a sum of processed facts. Order legs are null when the
/// order row no longer exists (purged); the refund row still
/// occupies its sweep keyset position. No customer PII.
/// </summary>
public sealed record OrderCommissionRefundDto(Guid OrderPaymentId, Guid OrderId,
    Guid? TenantId, Guid? BranchId, decimal RefundedAmount,
    decimal CumulativeRefunded, DateTime RefundedAtUtc,
    decimal? OrderTotal, string? Currency, DateTime? CompletedAtUtc);

/// <summary>
/// Trusted commission refund reader (system/platform caller only,
/// same posture as IOrderCommissionFactsReader).
/// GetCommissionRefundsForOrderAsync returns every refund row for
/// the order, oldest first. ListCommissionRefundsAsync is the
/// reconciliation sweep stream: refund rows at or after fromUtc,
/// keyset after (afterRefundedAtUtc, afterOrderPaymentId) when
/// both are supplied, ordered by (RefundedAtUtc, OrderPaymentId),
/// at most take rows.
/// </summary>
public interface IOrderCommissionRefundReader
{
    Task<IReadOnlyList<OrderCommissionRefundDto>> GetCommissionRefundsForOrderAsync(
        Guid orderId, CancellationToken ct = default);
    Task<OrderCommissionRefundPageDto> ListCommissionRefundsAsync(
        DateTime fromUtc, DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
        int take, CancellationToken ct = default);
    /// <summary>BILL-06 pre-statement drain leg: one tenant's
    /// refund rows at or after fromUtc (order still existing),
    /// same keyset discipline, looped to exhaustion.</summary>
    Task<OrderCommissionRefundPageDto> ListCommissionRefundsForTenantAsync(
        Guid tenantId, DateTime fromUtc,
        DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
        int take, CancellationToken ct = default);
}

/// <summary>One refund sweep-stream page: rows plus the last
/// refund-row position examined (purged-order rows included) and
/// the raw row count, so the sweep cursor advances past purged
/// orders instead of stalling.</summary>
public sealed record OrderCommissionRefundPageDto(
    IReadOnlyList<OrderCommissionRefundDto> Rows,
    DateTime? LastRefundedAtUtc, Guid? LastOrderPaymentId, int RowCount);

/// <summary>
/// Post-commit refund notification port (BILL-02 §4.1/§6.1),
/// implemented in Integration over Subscription's refund
/// processor. Called non-fatally from RefundPaymentAsync after
/// the refund commit for ALL order types (the pre-existing COD
/// reopen hook stays Delivery-only; commission reversals apply
/// to every channel/order type). Hook failure never blocks or
/// rolls back the refund — Subscription's sweep over refund
/// payment rows is the correctness leg, this hook is only
/// latency. Exactly-once lives in Subscription's
/// UNIQUE(OrderPaymentId), so duplicate delivery (including the
/// idempotent-replay re-offer) is harmless.
/// </summary>
public interface IOrderRefundNotifier
{
    Task OnOrderRefundedAsync(Guid tenantId, Guid orderId, Guid orderPaymentId,
        CancellationToken ct = default);
}
