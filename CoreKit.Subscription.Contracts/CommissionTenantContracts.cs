namespace CoreKit.Subscription.Contracts;

/// <summary>
/// BILL-08 (D-174): tenant commission reads — the five §9.2
/// endpoints' backend contract, frozen before any tenant FE
/// (BILL-10 is FE-only against this). Own tenant only, routes
/// carry no tenant id, subscription.view only (branch-manager
/// templates do not hold it — no commission surface, §10.3).
/// Tenant DTOs never carry: other levels' rate values, rate
/// reasons, actor ids, internal adjustment reasons, shadow data,
/// or another tenant's/branch's rows. Money names are the
/// canonical §8.5.5 vocabulary. BranchName is composed by the
/// Integration endpoint layer (Store's fact); the service leaves
/// it null.
/// </summary>

/// <summary>The current open Live slice as the tenant sees it
/// (§9.2 pinned definitions): PeriodStartUtc = max(slice start
/// containing now, open Live interval FromUtc, watermark),
/// PeriodEndUtc = that slice's end under the generator's own
/// derivation (§7.1: pattern boundary, truncated earlier by a
/// successor episode start or a billing-cycle switch; annual
/// slices include the 5-day stub). Figures count
/// live unstatemented accruals completed in
/// [PeriodStartUtc, PeriodEndUtc) only — open exceptions are
/// not in them (their commission is not yet known), they appear
/// only in the summary's OpenExceptionCount.</summary>
public sealed record TenantCommissionCurrentPeriodDto(
    DateTime PeriodStartUtc, DateTime PeriodEndUtc,
    decimal EligibleOrderTotal, int OrderCount,
    decimal AccruedCommission);

/// <summary>Tenant commission summary (§9.2). EnablementMode is
/// None | ShadowHidden | Live — a shadow interval is reported
/// as not-live and shadow figures are never exposed; CurrentPeriod
/// is non-null only while a Live interval is open and an episode
/// has started (Live opened against a future-dated episode
/// reports null until that episode starts — no invented period
/// or statement date, BILL-10 P1-2), and NextStatementAtUtc is
/// its PeriodEndUtc (null otherwise).
/// EffectiveRateSource is Branch | Tenant | Plan | Platform |
/// Missing (summary resolves at tenant level: Tenant → Plan →
/// Platform; branch legs inherit) and EffectiveRatePercent is
/// null exactly when Missing — never a fake zero. AccruedUnbilled
/// is the §8.5 global (live unstatemented accruals − unstatemented
/// refund reversals + unstatemented manual net, all periods
/// including late rows; may be negative, never clamped).
/// OutstandingCommission/OutstandingSubscription split open
/// Issued/Overdue invoices by purpose — never one combined
/// number: subscription purposes (Initial/Renewal/PlanChange)
/// are OutstandingSubscription and every other purpose,
/// Commission or unknown/legacy, is OutstandingCommission
/// (complement rule, same as platform attention/overview, so
/// no open bill vanishes from both totals). Paused is the
/// honest flag-off state: a Live interval
/// is open but the subscription.commission flag does not
/// evaluate on for this tenant, so accrual/issuance are paused
/// while issued history stays visible and payable; figures are
/// labelled paused, never zeroed.</summary>
public sealed record TenantCommissionSummaryDto(
    string Currency, string EnablementMode,
    decimal? EffectiveRatePercent, string? EffectiveRateSource,
    TenantCommissionCurrentPeriodDto? CurrentPeriod,
    decimal AccruedUnbilled,
    decimal OutstandingCommission, decimal OutstandingSubscription,
    decimal CommissionCreditBalance, decimal OverpaymentCreditBalance,
    int OpenExceptionCount, DateTime? NextStatementAtUtc,
    bool Paused = false,
    // CT-07 (D-176): trial subtotals from the CT-02 snapshot.
    // TrialAccruedUnbilled = live unstatemented trial accruals;
    // TrialStatemented = trial gross already on statements.
    // HasCommissionHistory drives tab visibility while dark:
    // issued history/debt stays visible, no history + not Live
    // means the tab is absent.
    decimal TrialAccruedUnbilled = 0m, decimal TrialStatemented = 0m,
    bool HasCommissionHistory = false, bool ConsentRecorded = false,
    // Fix cycle 1 P1-2: ConsentRecorded is bound to the rate +
    // source + branch-rate set shown now; a change flips
    // ConsentNeedsReacknowledgement so the acknowledgement is
    // reachable (Plan & bills overview) even while the Commission
    // tab is absent dark. IsTrialing scopes that recovery card.
    bool ConsentNeedsReacknowledgement = false,
    bool IsTrialing = false,
    // Commission billing tab (prototype round): current-period
    // breakdowns over exactly the CurrentPeriod predicate
    // (live unstatemented accruals in the period), so they foot
    // to the hero figures. Null/empty whenever CurrentPeriod is
    // null — in particular shadow/none never carry a breakdown.
    // BranchName is Integration-composed.
    IReadOnlyList<TenantCommissionBranchBreakdownDto>?
        BranchBreakdown = null,
    IReadOnlyList<TenantCommissionOrderTypeBreakdownDto>?
        OrderTypeBreakdown = null);

/// <summary>Current-period commission by branch. RatePercent is
/// the single rate every counted order at the branch paid, or
/// null when orders paid more than one rate in the period
/// (never an invented/blended rate).</summary>
public sealed record TenantCommissionBranchBreakdownDto(
    Guid BranchId, string? BranchName, decimal? RatePercent,
    int OrderCount, decimal EligibleOrderTotal,
    decimal CommissionAmount);

/// <summary>Current-period commission by order type bucket.
/// OrderType is Delivery | Pickup | DineIn | WhatsApp | Other:
/// WhatsApp-channel orders bucket as WhatsApp whatever their
/// fulfilment type, so buckets are disjoint and foot to the
/// period total.</summary>
public sealed record TenantCommissionOrderTypeBreakdownDto(
    string OrderType, int OrderCount, decimal EligibleOrderTotal,
    decimal CommissionAmount);

/// <summary>Tenant effective rate (§9.2, field-complete): the one
/// rate that governs this tenant (or the named own branch) at
/// the current instant, its source in plain words, and the
/// worked example on Rs 1,000. Never other levels' values,
/// never rate reasons, never the chain. Source is Branch |
/// Tenant | Plan | Platform | Missing; RatePercent and
/// ExampleCommission are null exactly when Missing, and
/// EffectiveFromUtc is null for the Plan/Missing legs (a plan
/// rate has no effective-dated row). The Plan leg is the
/// covering episode's pinned version, else the latest
/// episode's (current pinned) — the same display rule as the
/// platform preview (§9.1 #10); accrual itself stays
/// covering-only at completion (§5.2).</summary>
public sealed record TenantCommissionEffectiveRateDto(
    decimal? RatePercent, string Source, string SourceLabel,
    DateTime? EffectiveFromUtc, decimal ExampleOrderTotal,
    decimal? ExampleCommission);

/// <summary>One own statement summary (§9.2): canonical §8.5.5
/// money names plus the issued invoice's identity and live
/// outstanding (Total − Paid; zero when no invoice issued or
/// when settled). Kind is Canonical | Final |
/// SupplementalFinal. IssuanceState is the §8.1 vocabulary
/// (PendingIssuance | Issued | NotRequired, same field as the
/// platform statement DTO): PendingIssuance means the bill is
/// being prepared — InvoiceId/InvoiceNumber are null and
/// Outstanding is zero only because no invoice exists yet,
/// never because nothing is owed; AmountDueAtIssue is the
/// pre-credit amount until issuance finalizes it. NotRequired
/// is the zero-net/negative statement that will never get an
/// invoice. FE must render PendingIssuance distinctly from
/// both. No operation key, no creator crosses to the
/// tenant.</summary>
public sealed record TenantCommissionStatementDto(
    Guid Id, string Kind,
    DateTime PeriodStartUtc, DateTime PeriodEndUtc, string Currency,
    decimal GrossCommission, decimal ReversalTotal,
    decimal ManualAdjustmentNet, decimal PreCreditNet,
    decimal CommissionCreditApplied, decimal OverpaymentCreditApplied,
    decimal CreditEarned, decimal AmountDueAtIssue,
    int AccrualCount, int AdjustmentCount, int OpenExceptionCountAtIssue,
    DateTime IssuedAtUtc, Guid? InvoiceId, string? InvoiceNumber,
    DateTime? DueAtUtc, decimal? InvoiceTotal, decimal? InvoicePaid,
    decimal Outstanding, string IssuanceState,
    decimal TrialGrossCommission = 0m, decimal NonTrialGrossCommission = 0m,
    string? StatementNumber = null);

/// <summary>Branch × rate-band detail from claimed accruals
/// (§9.2). Source uses the tenant vocabulary (Plan, never
/// PlanVersion). BranchName is Integration-composed.</summary>
public sealed record TenantCommissionStatementBandDto(
    Guid BranchId, string? BranchName, decimal RatePercent,
    string Source, decimal EligibleOrderTotal, int OrderCount,
    decimal CommissionAmount);

/// <summary>One claimed adjustment line as the tenant sees it
/// (§9.2): Label is the derived tenant-safe label — the stored
/// internal Reason and actor never reach this DTO.
/// SignedAmount is display-only sign (refund reversal and
/// manual credit negative, manual debit positive); storage
/// stays positive magnitude + kind.</summary>
public sealed record TenantCommissionAdjustmentDto(
    string Kind, string Label, decimal SignedAmount,
    string? OrderNumber, DateTime CreatedAtUtc);

/// <summary>Statement detail (§9.2): summary + branch bands +
/// tenant-safe adjustment lines. Per-order proof comes from the
/// accruals endpoint with statementId, never embedded.
/// Cross-tenant statement id is 404 with the same shape as a
/// missing one.</summary>
public sealed record TenantCommissionStatementDetailDto(
    TenantCommissionStatementDto Statement,
    IReadOnlyList<TenantCommissionStatementBandDto> BranchBands,
    IReadOnlyList<TenantCommissionAdjustmentDto> Adjustments);

/// <summary>One per-order proof line (§9.2). Live rows only —
/// shadow accruals are never returned. RateSource uses the
/// tenant vocabulary (Branch | Tenant | Plan | Platform |
/// RecoveryOverride). BranchName is Integration-composed.</summary>
public sealed record TenantCommissionAccrualDto(
    Guid AccrualId, Guid OrderId, string OrderNumber,
    Guid BranchId, string? BranchName, string Channel,
    DateTime CompletedAtUtc, decimal OrderTotal,
    decimal RatePercent, string RateSource, decimal CommissionAmount,
    Guid? StatementId, bool IsTrialAtCompletion = false,
    string? OrderType = null);

/// <summary>One filter facet count, computed server-side over
/// every other active filter (the facet's own filter excluded,
/// so chip counts stay honest while a chip is selected).
/// Key is the facet value (order-type bucket, statement status
/// or year); BranchId/BranchName are set for branch facets
/// (BranchName Integration-composed).</summary>
public sealed record TenantCommissionFilterCountDto(
    string Key, int Count, Guid? BranchId = null,
    string? BranchName = null);

/// <summary>Orders-counted query (commission billing tab):
/// server pagination + filters. Search matches order number
/// (a leading # is ignored), order type and channel. OrderType
/// is a bucket (Delivery | Pickup | DineIn | WhatsApp | Other,
/// WhatsApp = WhatsApp channel, disjoint — see the breakdown
/// DTO); unknown values match nothing rather than widening.
/// FromUtc/ToUtc bound CompletedAtUtc [from, to). Sort is
/// newest (default) | commission-desc | total-desc; unknown
/// values fall back to newest. StatementId scopes to one
/// statement's claimed orders (statement detail proof).</summary>
public sealed record TenantCommissionAccrualQuery(
    Guid? StatementId = null, Guid? BranchId = null,
    string? Search = null, string? OrderType = null,
    DateTime? FromUtc = null, DateTime? ToUtc = null,
    string? Sort = null, int Page = 1, int PageSize = 10);

/// <summary>One server page of counted orders plus the filtered
/// subtotals and facet counts for the whole filtered set —
/// the client never sums a bounded page or fetches all rows.</summary>
public sealed record TenantCommissionAccrualPageDto(
    IReadOnlyList<TenantCommissionAccrualDto> Items,
    int Page, int PageSize, int TotalCount,
    decimal FilteredOrderTotal, decimal FilteredCommission,
    IReadOnlyList<TenantCommissionFilterCountDto> OrderTypeCounts,
    IReadOnlyList<TenantCommissionFilterCountDto> BranchCounts);

/// <summary>Past-statements query: server pagination + filters.
/// Search matches statement number, bill (invoice) number,
/// kind, and a month+year phrase (e.g. "Dec 2026") against the
/// statement period. Status is to-pay | settled (paid) |
/// pending-issuance | nothing-to-pay (no-bill) | credit,
/// derived exactly as the tenant UI derives it; unknown values
/// match nothing. Year filters the period-start year.</summary>
public sealed record TenantCommissionStatementQuery(
    string? Search = null, string? Status = null, int? Year = null,
    int Page = 1, int PageSize = 10);

/// <summary>One server page of past statements plus filtered
/// net (sum of PreCreditNet over the whole filtered set —
/// gross minus refunds plus corrections, before saved credit
/// is applied) and status/year facet counts.</summary>
public sealed record TenantCommissionStatementPageDto(
    IReadOnlyList<TenantCommissionStatementDto> Items,
    int Page, int PageSize, int TotalCount,
    decimal FilteredNetCommission,
    IReadOnlyList<TenantCommissionFilterCountDto> StatusCounts,
    IReadOnlyList<TenantCommissionFilterCountDto> YearCounts);

/// <summary>
/// Tenant commission reads (BILL-08, §9.2 five endpoints).
/// subscription.view re-checked in the service layer (D-030),
/// fail closed when actor/checker/tenant is absent; the tenant
/// is the resolved ambient tenant — no method takes a tenant
/// id, so cross-tenant access is unrepresentable and foreign
/// statement/branch ids answer 404. Tenant-context reads never
/// bypass the EF tenant filter (§3.2): the filter is the second
/// wall behind the service guard.
/// </summary>
public interface ICommissionTenantService
{
    Task<SubscriptionResult<TenantCommissionSummaryDto>>
        GetSummaryAsync(CancellationToken ct = default);
    Task<SubscriptionResult<TenantCommissionEffectiveRateDto>>
        GetEffectiveRateAsync(Guid? branchId,
            CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionPage<TenantCommissionStatementDto>>>
        ListStatementsAsync(int page, int pageSize,
            CancellationToken ct = default);
    /// <summary>Filtered/paginated past statements with server
    /// subtotal + facet counts (commission billing tab).</summary>
    Task<SubscriptionResult<TenantCommissionStatementPageDto>>
        ListStatementsPageAsync(TenantCommissionStatementQuery query,
            CancellationToken ct = default);
    Task<SubscriptionResult<TenantCommissionStatementDetailDto>>
        GetStatementAsync(Guid statementId,
            CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionPage<TenantCommissionAccrualDto>>>
        ListAccrualsAsync(Guid? statementId, Guid? branchId,
            int page, int pageSize, CancellationToken ct = default);
    /// <summary>Filtered/paginated counted orders with server
    /// subtotals + facet counts (commission billing tab).</summary>
    Task<SubscriptionResult<TenantCommissionAccrualPageDto>>
        ListAccrualsPageAsync(TenantCommissionAccrualQuery query,
            CancellationToken ct = default);
    /// <summary>CT-03 (D-176): the effective-rate disclosure as the
    /// merchant must see it now + consent state.</summary>
    Task<SubscriptionResult<TenantCommissionDisclosureDto>>
        GetDisclosureAsync(CancellationToken ct = default);
    /// <summary>CT-03: record merchant consent. Rate/source/text
    /// are server-derived; the client sends only the kind.
    /// Idempotent per (kind, wording version, rate, source,
    /// branch-rate set) for the current episode — enforced by a
    /// unique index, replay returns the standing record. The
    /// Enablement kind is refused (reserved; a platform act can
    /// never consent for the merchant).</summary>
    Task<SubscriptionResult<CommissionDisclosureDto>>
        RecordDisclosureAsync(RecordCommissionDisclosureRequest request,
            CancellationToken ct = default);
}
