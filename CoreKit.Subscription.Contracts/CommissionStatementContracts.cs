namespace CoreKit.Subscription.Contracts;

/// <summary>
/// BILL-06 (D-174): commission statements, shadow preview and the
/// commission-credit ledger schema (BILL-02 §7, §8.5, §9.5).
/// Statements are Issued-only, never voided/reopened/deleted;
/// corrections flow forward. Canonical periods are generate-due
/// only — no caller-supplied bounds exist anywhere in this
/// contract. BILL-07 issues the commission invoice inside the
/// claim transaction (PendingIssuance survives only as the
/// pre-BILL-07 backlog intent, drained exactly once by the next
/// generate pass); zero-net/negative statements record
/// NotRequired (negative mints commission credit). Shadow
/// preview is a non-claiming
/// computation, never a persisted statement row, and shadow
/// accruals are never claimed.
/// </summary>
public static class CommissionStatementKinds
{
    public const string Canonical = "Canonical";
    public const string Final = "Final";
    public const string SupplementalFinal = "SupplementalFinal";
    /// <summary>CT-05 (D-176): final statement for an expired/
    /// cancelled episode while the Live interval may still be
    /// open. Distinct from Final (Live-interval close) so the
    /// one-Final-per-interval rule and a later interval-close
    /// final both still hold; late rows claim onward exactly once.</summary>
    public const string EpisodeFinal = "EpisodeFinal";
}

public static class CommissionStatementIssuanceStates
{
    /// <summary>Zero-net or negative statement: no invoice will
    /// ever issue for it (negative minted credit instead).</summary>
    public const string NotRequired = "NotRequired";
    /// <summary>Positive statement whose commission invoice has
    /// not issued yet (BILL-07 issues it exactly once from this
    /// intent; credit application finalizes AmountDueAtIssue).</summary>
    public const string PendingIssuance = "PendingIssuance";
    public const string Issued = "Issued";
}

/// <summary>One issued statement summary (platform read #13).
/// Money names are the canonical §8.5 vocabulary:
/// PreCreditNetAmount = GrossCommission − ReversalTotal +
/// ManualAdjustmentNet (signed). AmountDueAtIssue is the
/// pre-credit amount while IssuanceState=PendingIssuance and the
/// credit-finalized amount once Issued. Status is Issued only.
/// TenantName is composed by the Integration endpoint layer
/// (tenant identity on the cross-tenant list, §9 #13); the
/// service leaves it null.</summary>
public sealed record CommissionStatementDto(Guid Id, Guid TenantId, Guid SubscriptionId,
    string Kind, Guid? SourceEnablementId, string OperationKey,
    DateTime PeriodStartUtc, DateTime PeriodEndUtc, string Currency,
    decimal GrossCommission, decimal ReversalTotal, decimal ManualAdjustmentNet,
    decimal PreCreditNetAmount, decimal CommissionCreditApplied,
    decimal OverpaymentCreditApplied, decimal CreditEarned, decimal AmountDueAtIssue,
    int AccrualCount, int AdjustmentCount, int OpenExceptionCountAtIssue,
    string Status, string IssuanceState, Guid? InvoiceId, DateTime? DueAtUtc,
    DateTime IssuedAtUtc, Guid? CreatedBy, string? TenantName = null,
    decimal TrialGrossCommission = 0m, decimal NonTrialGrossCommission = 0m,
    string? StatementNumber = null);

/// <summary>Branch × rate-band detail rendered from claimed
/// accruals (never stored as invoice lines, §7.4). BranchName
/// is Integration-composed on the platform statement detail
/// (BILL-11, additive trailing field): null when the branch
/// was deleted or name enrichment degraded — never a failed
/// read. Preview bands leave it null.</summary>
public sealed record CommissionStatementBandDto(Guid BranchId, decimal RatePercent,
    string RateSource, decimal EligibleOrderTotal, int OrderCount,
    decimal CommissionAmount, string? BranchName = null);

/// <summary>Statement detail (platform read #14): summary +
/// branch bands + claimed adjustments + exception count at
/// issue. Per-order lines come from the accruals endpoint (#21
/// with statementId), never embedded.</summary>
public sealed record CommissionStatementDetailDto(CommissionStatementDto Statement,
    IReadOnlyList<CommissionStatementBandDto> BranchBands,
    IReadOnlyList<CommissionAdjustmentDto> Adjustments);

/// <summary>Non-claiming preview (endpoint #22, §2.4). Mode is
/// Shadow or Live. Shadow aggregates unstatemented shadow rows
/// (never claimable, never invoiced); Live previews the next
/// generation claim set — a pending final/supplemental first,
/// otherwise the current canonical slice — with would-be totals,
/// branch bands and the open-exception count that would be
/// recorded. It stamps nothing and can run any number of times.
/// Period bounds are null when no interval/slice exists to
/// preview (honest empty state, never fake zeros with invented
/// bounds). PendingFinalState is the derived pending-final state
/// in the wire vocabulary (pending | pending_flag |
/// pending_exceptions | pending_episode, BILL-08 + additive
/// BILL-11: Live closed before the first episode starts and
/// still before its start, so no generating episode exists yet)
/// or null; the stored
/// FinalStatementState column keeps its PascalCase values.
/// EstimatedCreditApplied/EstimatedAmountDue apply the current
/// commission-credit then overpayment-credit balances (the §8.5.2
/// FIFO order) to a positive Live pre-credit net for display
/// only; actual application happens at issuance.</summary>
public sealed record CommissionPreviewDto(Guid TenantId, string Mode, string PreviewKind,
    DateTime? PeriodStartUtc, DateTime? PeriodEndUtc, string Currency,
    decimal GrossCommission, decimal ReversalTotal, decimal ManualAdjustmentNet,
    decimal PreCreditNetAmount, int AccrualCount, int AdjustmentCount,
    int OpenExceptionCount, decimal EligibleOrderTotal,
    IReadOnlyList<CommissionStatementBandDto> BranchBands,
    decimal CommissionCreditBalance, decimal OverpaymentCreditBalance,
    decimal EstimatedCreditApplied, decimal EstimatedAmountDue,
    string? PendingFinalState, bool FlagOn);

/// <summary>Outcome of one internal generate-due pass (the
/// #15 endpoint wraps this; the disable/Live→Shadow final
/// attempt and tests drive it directly). Generated carries the
/// statements created by this pass in period order;
/// SkippedZeroCount counts due periods that advanced the
/// watermark with no statement row. FinalStatement is the §2.2
/// vocabulary for a final pass: issued | pending_flag |
/// pending_exceptions | pending_episode | pending (claim
/// busy, BILL-11 O4 — additive; the flag is on, so it is
/// never pending_flag) | none; for a canonical
/// pass it is none (generate-due returns pending_episode when
/// its pending final is deferred for that reason).
/// BlockedReason is set when generation refused (flag off /
/// open exceptions on an unforced final / no generating episode
/// yet (subscription.commission_pending_episode) / drain
/// failure / persistent claim busy at retry exhaustion
/// (subscription.commission_claim_busy, additive)) —
/// nothing was claimed in that case. BacklogIssued counts
/// pre-existing PendingIssuance statements this pass issued
/// (invoice minted, credit spent) before generating — a
/// drain-only pass changed real money even when Generated is
/// empty, and callers must not report it as no-change
/// (BILL-08).</summary>
public sealed record CommissionGenerationResult(
    IReadOnlyList<CommissionStatementDto> Generated, int SkippedZeroCount,
    string FinalStatement, string? BlockedReason,
    int BacklogIssued = 0);

/// <summary>
/// Platform statement reads + preview (BILL-06 endpoints #13,
/// #14, #22). Reads require platform.subscriptions.manage OR
/// platform.commission.manage, re-checked in the service layer
/// (D-030), fail closed when actor/checker is absent. Tenant
/// scope is proven through ICommissionScopeDirectory where a
/// tenant id is supplied (unknown = 404, unverifiable = 503).
/// Generate-due (#15) and stranded-credit conversion (#23) are
/// the BILL-07 writes on this surface.
/// </summary>
public interface ICommissionStatementService
{
    Task<SubscriptionResult<SubscriptionPage<CommissionStatementDto>>> ListStatementsAsync(
        Guid? tenantId, int page, int pageSize, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionStatementDetailDto>> GetStatementAsync(
        Guid statementId, CancellationToken ct = default);
    Task<SubscriptionResult<CommissionPreviewDto>> PreviewAsync(
        Guid tenantId, string mode, CancellationToken ct = default);
    /// <summary>Endpoint #15: generate every due canonical slice
    /// in order (pending final first), or the final/supplemental
    /// when Final is set. platform.commission.manage write.
    /// Natural dedupe (§7.2.6): statement operation-key/period
    /// uniques + the watermark make repeated/concurrent calls
    /// return the existing outcome — never a second statement,
    /// invoice or credit spend; IdempotencyKey is accepted and
    /// validated for the wire contract but the dedupe arbiter is
    /// the natural key, so a replay answers Changed=false with
    /// the statements already standing for the due periods.
    /// Flag-off refuses 409 commission_disabled; an unforced
    /// exception-blocked final answers FinalStatement=
    /// pending_exceptions with BlockedReason set, and a final
    /// deferred because no episode has started yet answers
    /// FinalStatement=pending_episode with BlockedReason
    /// subscription.commission_pending_episode (any canonical
    /// statements generated first are still returned; nothing is
    /// claimed for the deferred final).</summary>
    Task<SubscriptionResult<CommissionGenerateDueDto>> GenerateDueAsync(
        Guid tenantId, CommissionGenerateDueRequest request,
        CancellationToken ct = default);
    /// <summary>Endpoint #23: convert stranded commission credit
    /// to a recorded cash refund (§8.5.4). Both platform keys,
    /// no open Live interval, partial allowed, idempotent.</summary>
    Task<SubscriptionResult<CommissionCreditConversionDto>>
        ConvertCommissionCreditAsync(Guid tenantId,
            CommissionCreditConversionRequest request,
            CancellationToken ct = default);
}

/// <summary>#15 body. No caller-supplied period bounds exist.
/// Force is meaningful only with Final and requires Reason
/// (audited); the force is recorded on the interval.</summary>
public sealed record CommissionGenerateDueRequest(
    bool Final = false, bool Force = false, string? Reason = null,
    string? IdempotencyKey = null);

/// <summary>#15 outcome. Generated = statements created by this
/// call in period order (each already Issued with its invoice
/// link, or NotRequired zero/negative). Existing = statements
/// already standing for due periods when this call created
/// none (the concurrent/repeated loser shape, §7.2.6) — a
/// backlog-drain-only pass surfaces the drained statement
/// here. Changed=false only when nothing was created AND no
/// pending-issuance backlog was issued (BILL-08).</summary>
public sealed record CommissionGenerateDueDto(
    IReadOnlyList<CommissionStatementDto> Generated,
    IReadOnlyList<CommissionStatementDto> Existing,
    int SkippedZeroCount, string FinalStatement, string? BlockedReason,
    bool Changed);

/// <summary>#23 body: partial conversion of stranded commission
/// credit. Amount PKR, &gt; 0, ≤ 2dp, ≤ balance inside the
/// money lock. Reason + idempotency key required.</summary>
public sealed record CommissionCreditConversionRequest(
    decimal Amount, string Reason, string IdempotencyKey);

/// <summary>One commission-credit spend row (issuance or
/// conversion), FIFO source order.</summary>
public sealed record CommissionCreditApplicationDto(
    Guid Id, Guid CreditId, Guid? StatementId, Guid? InvoiceId,
    Guid? MoneyCorrectionId, decimal Amount, DateTime CreatedAtUtc);

/// <summary>#23 outcome: the recorded paid-back act (the money
/// moves outside the system, like every refund here), the
/// remaining commission-credit balance, and the FIFO spends.
/// Changed=false on an idempotent replay.</summary>
public sealed record CommissionCreditConversionDto(
    MoneyCorrectionDto Correction, decimal Amount,
    decimal CommissionCreditBalanceAfter, bool Changed,
    IReadOnlyList<CommissionCreditApplicationDto> Applications);

/// <summary>
/// Trusted internal statement generator (system/platform caller
/// only, no permission check — callers are the enablement
/// close path after its own authorization, and BILL-07's
/// generate-due endpoint/lifecycle after theirs). Generate-due
/// only: canonical slices are derived from the watermark +
/// slice-pattern state, final/supplemental from the closed
/// Live interval; no caller bounds are accepted. Every pass
/// drains the tenant's accrual/refund/exception/marker streams
/// to the cutoff before claiming, claims atomically under the
/// per-tenant money lock, issuing the commission invoice in
/// the same transaction for a positive net (BILL-07 §8.1).
/// </summary>
public interface ICommissionStatementGenerator
{
    /// <summary>Generate every due canonical slice in order
    /// (pending final first when one is owed and unblocked).</summary>
    Task<CommissionGenerationResult> GenerateDueAsync(
        Guid tenantId, Guid? actorId, CancellationToken ct = default);
    /// <summary>Generate the final (or supplemental final) for
    /// the tenant's latest closed Live interval with a pending
    /// derivation. Force past open exceptions requires a reason
    /// (audited on the statement audit row).</summary>
    Task<CommissionGenerationResult> GenerateFinalAsync(
        Guid tenantId, Guid? actorId, bool force, string? reason,
        CancellationToken ct = default);
    /// <summary>CT-05 (D-176): final statement for an expired/
    /// cancelled episode ending at episodeEndUtc, exactly-once;
    /// due slices generate first. Flag-off generates nothing.</summary>
    Task<CommissionGenerationResult> GenerateEpisodeFinalAsync(
        Guid tenantId, DateTime episodeEndUtc, Guid? actorId,
        CancellationToken ct = default);
}
