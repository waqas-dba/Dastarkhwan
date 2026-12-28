namespace CoreKit.Subscription.Contracts;

/// <summary>
/// BILL-04 (D-174): commission enablement, accrual and exception
/// contracts. Eligibility is a recorded enablement interval
/// (Shadow|Live, half-open [FromUtc, ToUtc)); the
/// subscription.commission flag is a processing gate on top of it,
/// never an eligibility boundary — an order completing inside an
/// interval during a flag pause accrues on release, an order outside
/// every interval never accrues or exceptions whenever processed
/// (interval-structural zero backfill). Exactly one live fact per
/// order: an accrual XOR an open/waived exception XOR a terminal
/// skip. Money vocabulary is strings in DTOs, one spelling
/// everywhere (BILL-02 §9).
/// </summary>
public static class CommissionEnablementModes
{
    public const string Shadow = "Shadow";
    public const string Live = "Live";
    public const string None = "None";
}

/// <summary>Enable commission for one tenant in Shadow or Live mode.
/// Reason is required and audited. ForceFinal only matters when the
/// transition closes a Live interval (Live→Shadow): it records that
/// the final statement may issue despite open exceptions completed
/// before the close (BILL-02 §2.2).</summary>
public sealed record EnableCommissionRequest(string Mode, string Reason, bool ForceFinal = false);

/// <summary>Disable commission for one tenant: closes the open
/// interval at now. Always succeeds — flag kill switch, tenant Block
/// and open exceptions never block stopping charging. ForceFinal
/// records that the final statement may issue despite open
/// exceptions completed before the close.</summary>
public sealed record DisableCommissionRequest(string Reason, bool ForceFinal = false);

/// <summary>One recorded enablement interval. FinalStatementState is
/// the pending-final intent recorded when a Live interval closed
/// (Pending | PendingFlag | PendingExceptions; null = no final
/// owed/unknown yet). Statement issuance itself is BILL-06/07; the
/// authoritative pending derivation is unstatemented Live accruals
/// completed before ToUtc, so a later exception recovery can make a
/// final pending even when this reads null.</summary>
public sealed record CommissionEnablementDto(Guid Id, Guid TenantId, string Mode,
    DateTime FromUtc, DateTime? ToUtc, string Reason, Guid? CreatedBy, DateTime CreatedAtUtc,
    Guid? ClosedBy, DateTime? ClosedAtUtc, string? FinalStatementState);

/// <summary>Result of enable/disable. Changed=false is the
/// idempotent same-mode / already-disabled no-op (no interval churn,
/// no audit row, preconditions not re-checked). FinalStatement is
/// the BILL-02 §2.2 vocabulary only: issued | pending_flag |
/// pending_exceptions | pending_episode | none (pending_episode,
/// additive BILL-11: Live closed before the first episode
/// starts, final deferred until it starts; BILL-07 retired the
/// BILL-04 interim
/// "pending"; a ready final issues in the attempt, a blocked or
/// failed one derives to its pending value). Warnings carries
/// plain-words shadow
/// warnings (no rate resolves / flag off) — shadow enable has no
/// rate or flag precondition, surfacing exceptions is its purpose.</summary>
public sealed record CommissionEnablementChangeDto(CommissionEnablementDto? Enablement,
    bool Changed, string FinalStatement, IReadOnlyList<string> Warnings);

/// <summary>One leg of the effective-rate inheritance chain
/// (Branch → Tenant → PlanVersion → Platform). State is Set (a rate
/// governs this leg at the instant, explicit 0% included), Inherit
/// (nothing set here, the next leg decides) or Missing (platform
/// leg only: nothing set anywhere below either). Platform-only
/// surface: the full chain and other levels' values never reach a
/// tenant DTO.</summary>
public sealed record CommissionRateLegDto(string Level, string State, decimal? RatePercent,
    Guid? RateId, DateTime? EffectiveFromUtc, DateTime? EffectiveToUtc);

/// <summary>Effective-rate preview (endpoint #10): the full chain at
/// AtUtc, the resolved rate + source (Branch | Tenant | PlanVersion
/// | Platform, null when missing everywhere) with the worked Rs
/// example on 1,000, the tenant's current enablement mode
/// (None | Shadow | Live) and open-exception count. PlanVersionSource
/// states where the plan leg came from: Supplied (caller passed
/// planVersionId), CoveringEpisode (the §5.2 capture rule at AtUtc),
/// CurrentPinned (no covering episode, the latest episode's pinned
/// version) or None (no episode at all).</summary>
public sealed record CommissionEffectiveRateDto(Guid TenantId, Guid? BranchId, DateTime AtUtc,
    IReadOnlyList<CommissionRateLegDto> Legs, decimal? ResolvedRatePercent, string? ResolvedSource,
    decimal ExampleOrderTotal, decimal? ExampleCommission, string EnablementMode,
    int OpenExceptionCount, Guid? PlanVersionId, string PlanVersionSource);

/// <summary>One immutable accrual: the per-order commission fact.
/// RateSource is Branch | Tenant | PlanVersion | Platform |
/// RecoveryOverride; RateId is null exactly for PlanVersion and
/// RecoveryOverride. IsShadow rows are platform-visible only, never
/// claimable, never invoiced. StatementId is stamped once by
/// BILL-06/07 statement generation (plain column until the
/// statements table exists to FK to).</summary>
public sealed record CommissionAccrualDto(Guid Id, Guid TenantId, Guid? StoreId, Guid BranchId,
    Guid OrderId, string OrderNumber, string Channel, string OrderType,
    Guid? SubscriptionId, Guid? PlanVersionId, decimal OrderTotal, string Currency,
    decimal RatePercent, string RateSource, Guid? RateId, decimal CommissionAmount,
    DateTime CompletedAtUtc, DateTime AccruedAtUtc, bool IsShadow,
    Guid? StatementId, DateTime? StatementedAtUtc,
    string? SubscriptionStatusAtCompletion = null,
    bool IsTrialAtCompletion = false, int CalcVersion = 1);

/// <summary>One commission exception: a completed in-interval order
/// that could not accrue. Reason is NoRateConfigured |
/// CurrencyMismatch | OrderFactsMissing (precedence Facts → Currency
/// → NoRate); Status is Open | Resolved | Waived; ResolutionKind is
/// EffectiveRate | RecoveryOverride | Waived | ResolvedByAccrual.
/// Snapshot fields are nullable exactly so an OrderFactsMissing row
/// records what was present. SubscriptionId/PlanVersionId are
/// captured at first attempt and never re-captured (P0-2).
/// CurrencyMismatch is waive-only.</summary>
public sealed record CommissionExceptionDto(Guid Id, Guid TenantId, Guid? BranchId, Guid? StoreId,
    Guid OrderId, string? OrderNumber, string? Channel, string? OrderType,
    decimal? OrderTotal, string? Currency, DateTime CompletedAtUtc, bool IsShadow,
    Guid? SubscriptionId, Guid? PlanVersionId, string Reason, string Status,
    string? ResolutionKind, DateTime FirstSeenAtUtc, DateTime LastSeenAtUtc, int AttemptCount,
    Guid? ResolvedAccrualId, Guid? ResolvedBy, DateTime? ResolvedAtUtc, string? ResolutionNote,
    string? SubscriptionStatusAtCompletion = null, bool IsTrialAtCompletion = false);

/// <summary>Recover one exception (per-exception owner-approved act,
/// D2). Without RatePercent the rate re-resolves as at completion
/// (captured plan version + effective-dated legs at completion);
/// still missing is 409 commission_rate_still_missing — never silent
/// current-rate retroactivity. With RatePercent (0–100, ≤4dp) that
/// explicit override prices the accrual (RateSource=
/// RecoveryOverride). Reason and IdempotencyKey are required; the
/// same key + same payload replays the original accrual, the same
/// key + a different payload is 409 idempotency_conflict.</summary>
public sealed record RecoverCommissionExceptionRequest(string IdempotencyKey, string Reason,
    decimal? RatePercent = null);

/// <summary>Waive one exception: closes it with no accrual ever; the
/// order is permanently non-commissionable and reported as waived,
/// not missing. Reason required, audited.</summary>
public sealed record WaiveCommissionExceptionRequest(string Reason);

/// <summary>
/// Authoritative order facts as Subscription consumes them, through
/// the consumer-owned port below (Subscription never references
/// Orders contracts; the Integration adapter reads Orders' facts
/// reader). Money facts are nullable so a missing/invalid fact is
/// representable and becomes an OrderFactsMissing exception instead
/// of a crash or a silent skip: Total null/negative, Currency
/// null/blank/not a 3-letter code, BranchId null/empty, or
/// OrderNumber/Channel/OrderType absent. CompletedAtUtc null means
/// the order has not completed (not commissionable, terminal skip
/// for this attempt — the completion hook/sweep re-presents it).
/// </summary>
public sealed record CommissionOrderFacts(Guid OrderId, Guid TenantId, Guid? StoreId,
    Guid? BranchId, string? OrderNumber, string? Channel, string? OrderType,
    decimal? Total, string? Currency, DateTime? CompletedAtUtc);

/// <summary>
/// Consumer-owned order-facts port (BILL-02 §4.1). Implemented in
/// Integration over Orders.Contracts' commission facts reader.
/// Trusted system caller only: implementations read across tenants
/// by explicit id/keyset, so callers must already be authorized
/// (system scope for hook/sweep, platform guard for recovery).
/// ListCompletedAsync is the sweep stream: completion history rows
/// with CompletedAtUtc &gt;= fromUtc, keyset after
/// (afterCompletedAtUtc, afterOrderId), ordered by
/// (CompletedAtUtc, OrderId), at most take HISTORY rows.
/// </summary>
public interface ICommissionOrderFactsPort
{
    Task<CommissionOrderFacts?> GetAsync(Guid orderId, CancellationToken ct = default);
    Task<CommissionOrderFactsPage> ListCompletedAsync(
        DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
        CancellationToken ct = default);
    /// <summary>BILL-06 pre-statement drain leg: one tenant's
    /// completions in [fromUtc, toUtcExclusive), same keyset
    /// discipline. The drain loops this to exhaustion before
    /// claiming, so statement completeness never depends on one
    /// bounded global sweep pass or a deferred head elsewhere.</summary>
    Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
        Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
        DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
        CancellationToken ct = default);
}

/// <summary>One sweep-stream page. Rows carries facts for history
/// rows whose order still exists; a purged order's history row
/// contributes no row but still occupies its keyset position, so
/// LastCompletedAtUtc/LastOrderId always name the last HISTORY
/// position examined (null only on an empty page) and HistoryCount
/// is the raw history rows consumed. Paging and cursor advance are
/// driven by the history position, never by Rows.Count — a page
/// head of purged completions cannot stall the sweep.</summary>
public sealed record CommissionOrderFactsPage(IReadOnlyList<CommissionOrderFacts> Rows,
    DateTime? LastCompletedAtUtc, Guid? LastOrderId, int HistoryCount);

/// <summary>Outcome of processing one completed order. Outcome is
/// Accrued | AlreadyAccrued | ExceptionOpened | ExceptionUpdated
/// (material reason/snapshot change; AttemptCount moves) |
/// ExceptionUnchanged (retry found the same exception state;
/// AttemptCount does not inflate) | ExceptionAutoClosed (accrual
/// already stood, open exception healed to ResolvedByAccrual) |
/// AlreadyWaived | OutsideInterval (terminal skip, zero backfill) |
/// FlagOffDeferred (eligible but the flag is off for the tenant;
/// sweep catch-up on release) | NotCompleted | FactsUnattributable
/// (no tenant/completion identity — no row created, sweep records
/// LastError and retries).</summary>
public sealed record CommissionProcessingResult(string Outcome, Guid? AccrualId, Guid? ExceptionId);

/// <summary>One reconciliation sweep pass. The mandatory invariant:
/// every completed-in-interval order the pass touched ends as
/// accrual XOR exception XOR terminal-skip, with FlagOffDeferred
/// the only eligible-but-unprocessed remainder (progress cursor
/// held before it so release catch-up cannot fall out of the
/// lookback). Scanned counts history rows examined (progress +
/// lookback slices, purged rows included). NewWork is the worker
/// cadence signal: only genuinely new facts (accruals created,
/// exceptions opened or materially changed, anomalies healed) —
/// already-processed lookback rows, unchanged exception retries,
/// deferred rows and poison errors never count, so an idle pass
/// backs off instead of rescanning in a loop. HasBacklog means
/// the progress scan hit its page cap while still advancing, so
/// the next pass should run immediately to reach the newest rows;
/// a cap hit with the cursor held (flag-deferred head) is not
/// backlog and idles. RefundsRecorded/RefundsWaiting (BILL-05)
/// count reversal adjustments created — by the refund stream
/// legs or by an accrual-creation refund drive in the scan /
/// exception-retry legs — and refund rows left waiting on an
/// open exception; recorded reversals are NewWork, waiting
/// rows are not.</summary>
public sealed record CommissionSweepResult(int Scanned, int Accrued, int Exceptions,
    int TerminalSkips, int DeferredFlagOff, int Errors, int ExceptionsRetried,
    int NewWork = 0, bool HasBacklog = false,
    int RefundsRecorded = 0, int RefundsWaiting = 0);

/// <summary>
/// Trusted accrual processor: the completion-hook and sweep entry
/// points. No permission check — callers are the Integration hook
/// adapter (post-commit, non-fatal to the order) and the lifecycle
/// worker, both in RLS system scope. Exactly-once comes from the
/// per-order advisory lock + recheck of both tables + UNIQUE(OrderId)
/// arbiters, never from delivery guarantees.
/// </summary>
public interface ICommissionAccrualProcessor
{
    Task<CommissionProcessingResult> ProcessOrderAsync(
        Guid tenantId, Guid orderId, DateTime? completedAtUtc, CancellationToken ct = default);
    /// <summary>BILL-05 refund-hook entry point: process one refund
    /// payment row (orderPaymentId named by the hook), or every
    /// refund row for the order when null. Accrues first in the
    /// same pass when the order completed in-interval but no
    /// accrual/exception stands yet (§6.2 refund-before-accrual).
    /// Duplicate delivery is harmless: UNIQUE(OrderPaymentId) on
    /// adjustments is the arbiter. Returns one result per refund
    /// row processed (empty when the order has no refund rows or
    /// the refund port is unregistered — the sweep heals).</summary>
    Task<IReadOnlyList<CommissionRefundResult>> ProcessRefundsAsync(
        Guid tenantId, Guid orderId, Guid? orderPaymentId = null,
        CancellationToken ct = default);
    Task<CommissionSweepResult> SweepAsync(CancellationToken ct = default);
}

/// <summary>
/// Platform commission administration (BILL-04 endpoints #10, #11,
/// #12, #16–#18, #21 + accrual detail). Reads require
/// platform.subscriptions.manage OR platform.commission.manage;
/// writes require platform.commission.manage — re-checked in the
/// service layer in all cases (D-030), fail closed when actor or
/// checker is absent. Tenant/branch scope is proven through
/// ICommissionScopeDirectory before any read or write (unknown =
/// 404, unverifiable = 503, no row, no audit). Tenant-facing
/// surfaces are BILL-08/10 and do not exist yet.
/// </summary>
public interface ICommissionBillingService
{
    Task<SubscriptionResult<CommissionEnablementChangeDto>> EnableAsync(
        Guid tenantId, EnableCommissionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionEnablementChangeDto>> DisableAsync(
        Guid tenantId, DisableCommissionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionEffectiveRateDto>> GetEffectiveRateAsync(
        Guid tenantId, Guid? branchId, DateTime? atUtc, Guid? planVersionId,
        CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionPage<CommissionExceptionDto>>> ListExceptionsAsync(
        Guid? tenantId, string? status, int page, int pageSize, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionAccrualDto>> RecoverExceptionAsync(
        Guid exceptionId, RecoverCommissionExceptionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionExceptionDto>> WaiveExceptionAsync(
        Guid exceptionId, WaiveCommissionExceptionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionPage<CommissionAccrualDto>>> ListAccrualsAsync(
        Guid tenantId, Guid? statementId, Guid? branchId, bool? shadow,
        int page, int pageSize, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionAccrualDto>> GetAccrualAsync(
        Guid tenantId, Guid accrualId, CancellationToken ct = default);
}
