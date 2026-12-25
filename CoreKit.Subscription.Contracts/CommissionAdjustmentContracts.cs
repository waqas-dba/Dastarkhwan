namespace CoreKit.Subscription.Contracts;

/// <summary>
/// BILL-05 (D-174): commission adjustments — refund reversals and
/// manual corrections (BILL-02 §6). Adjustments are append-only
/// financial facts claimed by the next statement (BILL-06/07);
/// Amount is always a positive magnitude and the sign is carried
/// by Kind (RefundReversal/ManualCredit subtract, ManualDebit
/// adds). A refund reversal is keyed exactly once by the Orders
/// refund payment row; a manual adjustment is keyed by the
/// operator's idempotency key per tenant. Corrections of a
/// correction are another adjustment — nothing here is edited.
/// </summary>
public static class CommissionAdjustmentKinds
{
    public const string RefundReversal = "RefundReversal";
    public const string ManualCredit = "ManualCredit";
    public const string ManualDebit = "ManualDebit";
}

/// <summary>One append-only commission adjustment. Platform DTO:
/// Reason and ActorId are operator facts and never reach a tenant
/// surface (tenant statement lines use the derived plain-words
/// label, BILL-02 §9.2, BILL-08). RefundedAmount/
/// CumulativeRefundedAfter/CumulativeReversedAfter audit the
/// reversal computation and are set only for RefundReversal.
/// StatementId is stamped once by BILL-06/07 statement generation
/// (plain column until the statements table exists to FK to);
/// StatementId null + IsShadow false is the pending/unstatemented
/// state the list endpoint surfaces. IsShadow reversals follow
/// their accrual and are never claimed; manual adjustments are
/// never shadow (shadow corrections are preview notes, not money).</summary>
public sealed record CommissionAdjustmentDto(Guid Id, Guid TenantId, Guid? BranchId,
    Guid? AccrualId, Guid? OrderId, string Kind, Guid? OrderPaymentId,
    decimal? RefundedAmount, decimal? CumulativeRefundedAfter,
    decimal? CumulativeReversedAfter, decimal Amount, string Currency,
    bool IsShadow, string? Reason, Guid? ActorId, DateTime CreatedAtUtc,
    Guid? StatementId, DateTime? StatementedAtUtc);

/// <summary>Manual adjustment (endpoint #19, BILL-02 §6.3): the one
/// pre-invoice correction path. Kind is ManualCredit or
/// ManualDebit only — refund reversals are system facts, never an
/// operator payload. Amount &gt; 0, at most 2dp, PKR. Reason and
/// IdempotencyKey are required; the same key + same payload
/// replays the original adjustment, the same key + a different
/// payload is 409 subscription.idempotency_conflict. BranchId/
/// AccrualId, when supplied, must belong to the tenant (else 404);
/// an accrual link also names the order and, when BranchId is
/// omitted, the branch. The tenant must have a current or past
/// Live interval (409 subscription.commission_not_live in
/// shadow-only/never-live state). No amount cap is invented:
/// reason + permission + audit + the tenant-visible statement
/// line are the controls.</summary>
public sealed record CreateCommissionAdjustmentRequest(string Kind, decimal Amount,
    string Reason, string IdempotencyKey, Guid? BranchId = null, Guid? AccrualId = null);

/// <summary>
/// One Orders refund fact as Subscription consumes it, through the
/// consumer-owned port below (Subscription never references Orders
/// contracts; the Integration adapter reads Orders' refund
/// reader). CumulativeRefunded is Orders' cumulative refunded
/// total for the order AT READ TIME (BILL-02 §6.1: the reversal
/// target reads the cumulative total at processing time, never a
/// sum of facts processed so far, so out-of-order refund
/// processing stays correct). TenantId/BranchId/OrderTotal/
/// Currency/CompletedAtUtc are the order facts the terminal
/// classification (§6.2) needs; they are null when the order row
/// no longer exists (purged) — an existing accrual still prices
/// the reversal, and with neither accrual nor order the refund is
/// a terminal no-op. No customer PII.
/// </summary>
public sealed record CommissionRefundFacts(Guid OrderPaymentId, Guid OrderId,
    Guid? TenantId, Guid? BranchId, decimal RefundedAmount,
    decimal CumulativeRefunded, DateTime RefundedAtUtc,
    decimal? OrderTotal, string? Currency, DateTime? CompletedAtUtc);

/// <summary>One refund sweep-stream page: refund rows (purged-order
/// rows included, order facts null) plus the last refund-row
/// position examined and the raw row count, so paging/cursor
/// advance never depend on how many orders still exist.</summary>
public sealed record CommissionRefundFactsPage(IReadOnlyList<CommissionRefundFacts> Rows,
    DateTime? LastRefundedAtUtc, Guid? LastOrderPaymentId, int RowCount);

/// <summary>
/// Consumer-owned refund-facts port (BILL-02 §4.1/§6.1).
/// Implemented in Integration over Orders.Contracts' commission
/// refund reader. Trusted system caller only: implementations
/// read across tenants by explicit id/keyset, so callers must
/// already be authorized (system scope for hook/sweep).
/// GetForOrderAsync returns every refund row for the order,
/// oldest first, each carrying the order's current cumulative
/// refunded total. ListRefundsAsync is the sweep stream: refund
/// rows with RefundedAtUtc &gt;= fromUtc, keyset after
/// (afterRefundedAtUtc, afterOrderPaymentId), ordered by
/// (RefundedAtUtc, OrderPaymentId), at most take rows.
/// </summary>
public interface ICommissionRefundFactsPort
{
    Task<IReadOnlyList<CommissionRefundFacts>> GetForOrderAsync(
        Guid orderId, CancellationToken ct = default);
    Task<CommissionRefundFactsPage> ListRefundsAsync(
        DateTime fromUtc, DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
        int take, CancellationToken ct = default);
    /// <summary>BILL-06 pre-statement drain leg: one tenant's
    /// refund rows at or after fromUtc (orders still existing —
    /// a purged order's reversal is owned by the durable
    /// pending-drive marker on its accrual), same keyset
    /// discipline, looped to exhaustion before claiming.</summary>
    Task<CommissionRefundFactsPage> ListRefundsForTenantAsync(
        Guid tenantId, DateTime fromUtc,
        DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
        int take, CancellationToken ct = default);
}

/// <summary>Outcome of processing one refund fact (BILL-02 §6.2
/// terminal classification). Outcome is ReversalRecorded (an
/// adjustment row now exists for this refund payment row,
/// possibly 0.00 — the row is the receipt) | AlreadyRecorded
/// (duplicate hook/sweep delivery, exactly-once held) |
/// WaitingOnException (open exception for the order: no row yet,
/// the sweep cursor holds and recovery/waive decides) |
/// FlagOffDeferred (accrual exists or would be created, but the
/// subscription.commission flag is off for the tenant at
/// processing; sweep catch-up on release, mirroring accrual) |
/// TerminalNoOp (outside every interval, never completed,
/// waived, or order gone with no accrual — never counted as
/// pending) | FactsUnattributable (tenant mismatch between the
/// refund fact and the standing accrual/exception — poison row,
/// sweep records LastError and moves on).</summary>
public sealed record CommissionRefundResult(string Outcome, Guid? AdjustmentId,
    decimal? Amount);

/// <summary>
/// Platform manual-adjustment administration (BILL-05 endpoints
/// #19/#20 + adjustment detail). Create requires
/// platform.commission.manage; reads require
/// platform.subscriptions.manage OR platform.commission.manage —
/// re-checked in the service layer in all cases (D-030), fail
/// closed when actor or checker is absent. Tenant/branch scope
/// is proven through ICommissionScopeDirectory before any read or
/// write (unknown = 404, unverifiable = 503, no row, no audit).
/// Manual creation is deliberately NOT flag-gated: the flag gates
/// accrual/reversal creation and statement issuance (§2.3), never
/// an operator's recorded correction (the waive/disable posture);
/// the Live-interval rule (§6.3) is its state gate.
/// </summary>
public interface ICommissionAdjustmentService
{
    Task<SubscriptionResult<CommissionAdjustmentDto>> CreateManualAdjustmentAsync(
        Guid tenantId, CreateCommissionAdjustmentRequest request,
        CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionPage<CommissionAdjustmentDto>>> ListAdjustmentsAsync(
        Guid tenantId, string? kind, Guid? accrualId, Guid? orderId, bool? shadow,
        bool? pending, int page, int pageSize, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionAdjustmentDto>> GetAdjustmentAsync(
        Guid tenantId, Guid adjustmentId, CancellationToken ct = default);
}
