using CoreKit.Subscription.Contracts;

namespace CoreKit.Subscription.Domain;

/// <summary>
/// One effective-dated commission rate row (BILL-03, D-174) for the
/// Platform, Tenant or Branch scope — the plan leg is the nullable
/// column on the plan version, never a row here. Half-open interval
/// [EffectiveFromUtc, EffectiveToUtc): an order completing exactly at
/// From uses this rate, exactly at To uses the successor/inherited
/// rate. Append-only except the three whitelisted mutations the
/// DbContext save guard enforces: closing (EffectiveToUtc written
/// once), predecessor EffectiveToUtc adjustment while its successor is
/// still scheduled, and CancelledAtUtc on a scheduled row replaced or
/// removed before taking effect. Resolution and overlap checks ignore
/// cancelled rows. Explicit 0% is a real rate; there is no IsEnabled.
/// Reason is the operator's internal note, required on every write and
/// never tenant-visible. BranchId is a plain value (Store-owned, no
/// cross-schema FK); branch↔tenant pairing is validated at write time
/// through ICommissionScopeDirectory.
/// </summary>
public sealed class CommissionRate
{
    public Guid Id { get; set; }
    public CommissionRateScope Scope { get; set; }
    /// <summary>Set for Tenant/Branch scope, null for Platform.</summary>
    public Guid? TenantId { get; set; }
    /// <summary>Set only for Branch scope.</summary>
    public Guid? BranchId { get; set; }
    /// <summary>Percent (3 = 3%), 0–100 inclusive, numeric(9,4).</summary>
    public decimal RatePercent { get; set; }
    public DateTime EffectiveFromUtc { get; set; }
    public DateTime? EffectiveToUtc { get; set; }
    public DateTime? CancelledAtUtc { get; set; }
    public string Reason { get; set; } = null!;
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>
/// One commission enablement interval (BILL-04, BILL-02 §2.2): the
/// financial eligibility record. An order is commissionable iff its
/// completion instant falls inside an interval for its tenant —
/// half-open [FromUtc, ToUtc), so completion exactly at FromUtc is
/// inside and exactly at ToUtc belongs to a contiguous successor or
/// to the gap. Shadow intervals accrue IsShadow rows that are never
/// claimable or invoiced; no interval means terminal skip forever
/// (zero backfill is interval-structural). Intervals for a tenant
/// never overlap (service validation under the per-tenant lock; one
/// open interval per tenant by partial unique). The only mutation is
/// closing (ToUtc/ClosedBy/ClosedAtUtc + the pending-final intent
/// recorded at close), enforced by the DbContext save guard.
/// FinalStatementState/FinalForceRequested record the pending-final
/// intent when a Live interval closes — issuance is BILL-06/07 and
/// the authoritative pending derivation stays the unstatemented
/// Live accruals completed before ToUtc.
/// </summary>
public sealed class CommissionEnablement
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    /// <summary>Shadow | Live (CommissionEnablementModes).</summary>
    public string Mode { get; set; } = null!;
    public DateTime FromUtc { get; set; }
    public DateTime? ToUtc { get; set; }
    public string Reason { get; set; } = null!;
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? ClosedBy { get; set; }
    public DateTime? ClosedAtUtc { get; set; }
    /// <summary>Pending | PendingFlag | PendingExceptions, recorded
    /// only when a Live interval closes with a final owed; null
    /// otherwise (open, shadow, or nothing unstatemented).</summary>
    public string? FinalStatementState { get; set; }
    /// <summary>Operator forced the final past open exceptions at
    /// close (BILL-07 records OpenExceptionCountAtIssue then).</summary>
    public bool FinalForceRequested { get; set; }
}

/// <summary>
/// One immutable commission accrual (BILL-04, BILL-02 §4.2):
/// UNIQUE(OrderId) is the exactly-once arbiter. Full snapshot —
/// order total/currency, rate percent/source/row, tenant/branch,
/// episode + pinned plan version captured at first processing
/// (P0-2), completion instant, channel/order type — so every rupee
/// is traceable to an order line without re-reading Orders. Amount
/// is per-order Round(Total × RatePercent / 100, 2, AwayFromZero)
/// (D9); explicit 0% and zero-total orders accrue a 0.00 row as
/// proof of processing. Append-only except the claim stamp
/// (StatementId/StatementedAtUtc from null, once, BILL-06/07),
/// enforced by the save guard. BranchId/StoreId/OrderId are plain
/// values (Store/Orders-owned, no cross-schema FK); StatementId is
/// a plain column until BILL-06 creates the statements table to
/// composite-FK to.
/// </summary>
public sealed class CommissionAccrual
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? StoreId { get; set; }
    public Guid BranchId { get; set; }
    public Guid OrderId { get; set; }
    public string OrderNumber { get; set; } = null!;
    public string Channel { get; set; } = null!;
    public string OrderType { get; set; } = null!;
    public Guid? SubscriptionId { get; set; }
    public Guid? PlanVersionId { get; set; }
    public decimal OrderTotal { get; set; }
    public string Currency { get; set; } = null!;
    public decimal RatePercent { get; set; }
    /// <summary>Branch | Tenant | PlanVersion | Platform | RecoveryOverride.</summary>
    public string RateSource { get; set; } = null!;
    /// <summary>Null iff RateSource is PlanVersion or RecoveryOverride.</summary>
    public Guid? RateId { get; set; }
    public decimal CommissionAmount { get; set; }
    public DateTime CompletedAtUtc { get; set; }
    public DateTime AccruedAtUtc { get; set; }
    public bool IsShadow { get; set; }
    public Guid? StatementId { get; set; }
    public DateTime? StatementedAtUtc { get; set; }
    /// <summary>CT-02 (D-176): subscription status snapshot at the
    /// order's completion instant, derived at first processing from
    /// the covering episode (trial window first, then cancellation,
    /// then the episode status). Null when no episode covered
    /// completion or the row predates CT-02. Never re-derived.</summary>
    public string? SubscriptionStatusAtCompletion { get; set; }
    /// <summary>CT-02: the order completed inside the episode's
    /// trial window. This is the trial-vs-paid split key — it
    /// survives TrialEndsAtUtc being cleared at conversion, which
    /// is why it is stored, not derived at read time.</summary>
    public bool IsTrialAtCompletion { get; set; }
    /// <summary>CT-08: formula version (CommissionCalc). Pre-CT
    /// rows backfill to 1, the only formula ever shipped.</summary>
    public int CalcVersion { get; set; } = 1;
}

/// <summary>
/// One commission exception (BILL-04, BILL-02 §5.1): a completed
/// in-interval order that could not accrue, UNIQUE(OrderId). The one
/// deliberately mutable operational table — status/attempts/
/// resolution move; money snapshots are operator context only and
/// recovery re-reads authoritative order facts. Snapshot fields are
/// nullable exactly so an OrderFactsMissing row records what was
/// present; TenantId/OrderId/CompletedAtUtc are always present (an
/// unattributable order creates no row). SubscriptionId/
/// PlanVersionId are captured at first attempt and never
/// re-captured, so delayed recovery prices from the episode that
/// covered completion, never the current pinned version (P0-2).
/// </summary>
public sealed class CommissionException
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? BranchId { get; set; }
    public Guid? StoreId { get; set; }
    public Guid OrderId { get; set; }
    public string? OrderNumber { get; set; }
    public string? Channel { get; set; }
    public string? OrderType { get; set; }
    public decimal? OrderTotal { get; set; }
    public string? Currency { get; set; }
    public DateTime CompletedAtUtc { get; set; }
    public bool IsShadow { get; set; }
    public Guid? SubscriptionId { get; set; }
    public Guid? PlanVersionId { get; set; }
    /// <summary>NoRateConfigured | CurrencyMismatch | OrderFactsMissing.</summary>
    public string Reason { get; set; } = null!;
    /// <summary>Open | Resolved | Waived.</summary>
    public string Status { get; set; } = null!;
    /// <summary>EffectiveRate | RecoveryOverride | Waived | ResolvedByAccrual.</summary>
    public string? ResolutionKind { get; set; }
    public DateTime FirstSeenAtUtc { get; set; }
    public DateTime LastSeenAtUtc { get; set; }
    public int AttemptCount { get; set; }
    public Guid? ResolvedAccrualId { get; set; }
    public Guid? ResolvedBy { get; set; }
    public DateTime? ResolvedAtUtc { get; set; }
    public string? ResolutionNote { get; set; }
    /// <summary>Recover idempotency: the key + payload fingerprint
    /// of the recovery that resolved this row, so a replay returns
    /// the original accrual and a same-key/different-payload retry
    /// conflicts instead of repricing.</summary>
    public string? ResolutionIdempotencyKey { get; set; }
    public string? ResolutionFingerprint { get; set; }
    /// <summary>CT-02 (D-176): trial/status snapshot captured with
    /// the episode at first attempt, immutable like the other
    /// capture fields; recovery stamps it onto the accrual so a
    /// recovered trial order still splits as trial.</summary>
    public string? SubscriptionStatusAtCompletion { get; set; }
    public bool IsTrialAtCompletion { get; set; }
}

/// <summary>
/// One append-only commission adjustment (BILL-05, BILL-02 §6.1):
/// a refund reversal keyed exactly once by the Orders refund
/// payment row, or a manual credit/debit keyed by the operator's
/// idempotency key per tenant. Amount is a positive magnitude;
/// sign is by Kind (RefundReversal/ManualCredit subtract,
/// ManualDebit adds). Reversal amount is the cumulative-target
/// formula min(C, Round(C × R / T, 2, AwayFromZero)) − prior
/// reversals, so partial/multiple refunds foot exactly to the
/// accrual commission on a full refund and never exceed it; a
/// 0.00 reversal is recorded anyway as proof the refund fact was
/// processed. BranchId/AccrualId are required for RefundReversal
/// (composite FK (TenantId, AccrualId) → accruals Restrict) and
/// optional for manual tenant-level corrections; OrderId/
/// OrderPaymentId are plain Orders-owned values. Reason is
/// required for manual kinds and never tenant-visible; ActorId
/// is the operator for manual kinds, null for system reversals.
/// Append-only except the claim stamp (StatementId/
/// StatementedAtUtc from null, once, BILL-06/07; a shadow
/// adjustment can never be claimed), enforced by the save guard.
/// StatementId is a plain column until BILL-06 creates the
/// statements table to composite-FK to (accrual precedent).
/// </summary>
public sealed class CommissionAdjustment
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? BranchId { get; set; }
    public Guid? AccrualId { get; set; }
    public Guid? OrderId { get; set; }
    /// <summary>RefundReversal | ManualCredit | ManualDebit.</summary>
    public string Kind { get; set; } = null!;
    /// <summary>Orders refund payment row; set iff RefundReversal.</summary>
    public Guid? OrderPaymentId { get; set; }
    /// <summary>Manual kinds only; unique per tenant where set.</summary>
    public string? IdempotencyKey { get; set; }
    public string? IdempotencyFingerprint { get; set; }
    /// <summary>This refund row's amount (RefundReversal only).</summary>
    public decimal? RefundedAmount { get; set; }
    /// <summary>Orders cumulative refunded total the target read.</summary>
    public decimal? CumulativeRefundedAfter { get; set; }
    /// <summary>Prior reversals + this adjustment, after posting.</summary>
    public decimal? CumulativeReversedAfter { get; set; }
    /// <summary>Positive magnitude, numeric(18,2); sign by Kind.</summary>
    public decimal Amount { get; set; }
    public string Currency { get; set; } = null!;
    public bool IsShadow { get; set; }
    public string? Reason { get; set; }
    public Guid? ActorId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? StatementId { get; set; }
    public DateTime? StatementedAtUtc { get; set; }
}

/// <summary>
/// Reconciliation sweep cursor (BILL-04, BILL-02 §4.1): one row per
/// stream ("completed-orders", lookback/retry rotations, and the
/// BILL-05 refund stream pair). The
/// cursor is an optimization, never truth — every pass also
/// re-scans the trailing 7 days and unique constraints arbitrate.
/// System-only RLS: no tenant/platform read path; LastError carries
/// no secrets/PII (exception type + order id only).
/// </summary>
public sealed class CommissionSyncState
{
    public string Stream { get; set; } = null!;
    public DateTime? LastTimestampUtc { get; set; }
    public Guid? LastId { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public int LastBatchCount { get; set; }
    public string? LastError { get; set; }
}

/// <summary>
/// One issued commission statement (BILL-06, BILL-02 §7.4):
/// Issued-only, never voided/reopened/deleted, insert-only after
/// commit except the one BILL-07 issuance transition
/// (PendingIssuance → Issued stamps InvoiceId/DueAtUtc and the
/// credit-applied amounts exactly once — the phase-split
/// issuance intent; totals, period and claim never move).
/// Totals are aggregated from the atomically claimed set only
/// (§7.2) and foot by DB check:
/// PreCreditNetAmount = GrossCommission − ReversalTotal +
/// ManualAdjustmentNet. Kind is Canonical | Final |
/// SupplementalFinal; SourceEnablementId names the closed Live
/// interval a final/supplemental belongs to (null canonical).
/// OperationKey is the generation idempotency arbiter
/// (commission:{subscriptionId}:{periodStartTicks}, final
/// variant commission:{subscriptionId}:final:{periodEndTicks},
/// supplemental adds the generation ticks); unique
/// (TenantId, SubscriptionId, PeriodStartUtc, PeriodEndUtc)
/// beside it. A positive statement records
/// IssuanceState=PendingIssuance until BILL-07 issues its
/// separate Purpose=Commission invoice; zero-net records
/// NotRequired with no invoice; negative records NotRequired
/// and mints commission credit (CreditEarned = −net).
/// </summary>
public sealed class CommissionStatement
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    /// <summary>Generating episode (§7.1); claiming is tenant-wide.</summary>
    public Guid SubscriptionId { get; set; }
    public string Kind { get; set; } = null!;
    public Guid? SourceEnablementId { get; set; }
    public string OperationKey { get; set; } = null!;
    public DateTime PeriodStartUtc { get; set; }
    public DateTime PeriodEndUtc { get; set; }
    public string Currency { get; set; } = null!;
    public decimal GrossCommission { get; set; }
    public decimal ReversalTotal { get; set; }
    /// <summary>Signed: ManualDebit − ManualCredit claimed.</summary>
    public decimal ManualAdjustmentNet { get; set; }
    /// <summary>Signed pre-credit net (the §8.5 canonical name).</summary>
    public decimal PreCreditNetAmount { get; set; }
    public decimal CommissionCreditApplied { get; set; }
    public decimal OverpaymentCreditApplied { get; set; }
    public decimal CreditEarned { get; set; }
    public decimal AmountDueAtIssue { get; set; }
    public int AccrualCount { get; set; }
    public int AdjustmentCount { get; set; }
    public int OpenExceptionCountAtIssue { get; set; }
    /// <summary>Issued only in MVP; payment state lives on the invoice.</summary>
    public string Status { get; set; } = null!;
    /// <summary>NotRequired | PendingIssuance | Issued.</summary>
    public string IssuanceState { get; set; } = null!;
    public Guid? InvoiceId { get; set; }
    public DateTime? DueAtUtc { get; set; }
    public DateTime IssuedAtUtc { get; set; }
    /// <summary>Null = lifecycle/system generation.</summary>
    public Guid? CreatedBy { get; set; }
    /// <summary>CT-02 (D-176): gross split by the CT-02 trial
    /// snapshot of the claimed accruals. Trial + NonTrial =
    /// GrossCommission (DB-checked). Pre-CT statements backfill
    /// NonTrial = Gross (their split is unreconstructable — the
    /// honest label, never an invented trial figure).</summary>
    public decimal TrialGrossCommission { get; set; }
    public decimal NonTrialGrossCommission { get; set; }
    /// <summary>CT-08: immutable human number
    /// DK-COM-{yyyyMMdd}-{per-tenant seq}, assigned inside the
    /// claim transaction under the money lock. Null on pre-CT
    /// statements (never renumbered retroactively).</summary>
    public string? StatementNumber { get; set; }
}

/// <summary>
/// One commission disclosure/consent record (CT-03, D-176):
/// append-only proof of the effective rate + approved wording the
/// merchant was shown and acknowledged (trial start, enablement,
/// or from the commission surface). Rate/source/text are
/// server-derived at record time; RatePercent null means the
/// missing-rate warning was shown. Tenant reads own rows;
/// platform/system write on the merchant's behalf only through
/// the tenant consent endpoint (actor stamped).
/// </summary>
public sealed class CommissionDisclosure
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? SubscriptionId { get; set; }
    /// <summary>TrialStart | Enablement | MerchantAcknowledgement.</summary>
    public string Kind { get; set; } = null!;
    public int DisclosureVersion { get; set; }
    public decimal? RatePercent { get; set; }
    /// <summary>Branch | Tenant | Plan | Platform | Missing.</summary>
    public string? RateSource { get; set; }
    /// <summary>None | ShadowHidden | Live as shown to merchant.</summary>
    public string? EnablementMode { get; set; }
    public string DisclosureText { get; set; } = null!;
    /// <summary>Fix cycle 1 P1-2: canonical branch special-rate set
    /// shown with this consent ("branchIdN:rate;..." sorted, empty
    /// when none). Consent is bound to it: a branch rate appearing
    /// or changing re-asks the merchant. Part of the unique
    /// idempotency index.</summary>
    public string BranchRatesSnapshot { get; set; } = "";
    public Guid? ActorId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>
/// Per-tenant statement-generation state (BILL-06, BILL-02
/// §7.1): the watermark (last closed period end, including
/// zero-row skips, so dormant tenants do not rescan years of
/// empty slices) and the stored slice-pattern state (anchor +
/// Monthly|Annual cycle). The pattern is stored, not re-derived
/// from history; exactly two events re-anchor (generating-
/// episode change, billing-cycle switch within an episode),
/// each truncating the slice in progress at the event instant.
/// Mutable operational state, not a financial fact.
/// </summary>
public sealed class CommissionTenantState
{
    public Guid TenantId { get; set; }
    public DateTime? LastStatementPeriodEndUtc { get; set; }
    public DateTime? SlicePatternAnchorUtc { get; set; }
    /// <summary>Monthly | Annual (BillingCycle vocabulary).</summary>
    public string? SlicePatternCycle { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>
/// One commission-credit earn (BILL-06, BILL-02 §8.5):
/// append-only ledger, earned only by a negative statement
/// (SourceKind=NegativeStatement, SourceStatementId unique —
/// there is no ManualGrant source, §6.3). Balance per
/// (TenantId, Currency) = Σ earn − Σ applications, never
/// negative, offsets future commission bills only, carries
/// indefinitely. Application to invoices is BILL-07;
/// stranded-credit conversion is BILL-07 (§8.5.4).
/// </summary>
public sealed class CommissionCredit
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Currency { get; set; } = null!;
    /// <summary>Positive magnitude, numeric(18,2).</summary>
    public decimal Amount { get; set; }
    public string SourceKind { get; set; } = null!;
    /// <summary>BILL-07: NOT NULL — the negative statement is
    /// the only mint source, so every earn names it.</summary>
    public Guid SourceStatementId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>
/// One commission-credit application (BILL-06 schema, BILL-07
/// acts): insert-only, FIFO by earn time. Exactly one shape by
/// DB check — (StatementId + InvoiceId set, MoneyCorrectionId
/// null) for application at commission-invoice issuance, XOR
/// (StatementId + InvoiceId null, MoneyCorrectionId set) for
/// stranded-credit conversion (§8.5.4, composite FK
/// (TenantId, MoneyCorrectionId) → SUB_MoneyCorrections
/// (TenantId, Id)). Commission invoices are never voided, so
/// no application-reversal kind is modelled.
/// </summary>
public sealed class CommissionCreditApplication
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid CreditId { get; set; }
    public Guid? StatementId { get; set; }
    public Guid? InvoiceId { get; set; }
    public Guid? MoneyCorrectionId { get; set; }
    /// <summary>Positive magnitude, numeric(18,2).</summary>
    public decimal Amount { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>
/// Durable pending refund-drive marker (BILL-06, BILL-05 P1
/// residual): one row per order whose accrual stands but whose
/// refund drive has not yet reached a decided outcome for
/// every refund row. Staged in the same transaction that
/// creates/heals the accrual (and before any drive attempt),
/// deleted only when a full drive decides every row
/// (recorded / already recorded / terminal). A transient drive
/// throw, a flag-off deferral, a waiting exception or a process
/// crash therefore leaves a durable re-drive obligation the
/// sweep rotation and the pre-statement drain retry — a
/// reversal can no longer be lost outside stream reach.
/// Operational state, not a financial fact; system-only RLS.
/// </summary>
public sealed class CommissionRefundDrive
{
    public Guid OrderId { get; set; }
    public Guid TenantId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public int AttemptCount { get; set; }
    public string? LastError { get; set; }
}
