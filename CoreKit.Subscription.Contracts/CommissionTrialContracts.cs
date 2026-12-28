namespace CoreKit.Subscription.Contracts;

/// <summary>
/// CT-01…CT-10 (D-176, 2026-12-28): commission trial billing on
/// Collection Option A (normal cycle). Additive contract surface:
/// disclosure/consent, trial-start activation readiness, platform
/// money dashboard/export, and the calc-version / disclosure-version
/// constants every new row stamps. Nothing here enables charging —
/// the subscription.commission flag stays born-dark and Live
/// enablement stays the existing explicit platform act behind the
/// owner's rates/tax/shadow/RLS/go-live gates.
/// </summary>
public static class CommissionCalc
{
    /// <summary>CT-08: formula version stamped on every accrual.
    /// 1 = D-174: Round(Order.Total × RatePercent / 100, 2,
    /// AwayFromZero) on the entire Total (tax/service/delivery
    /// included, order discount already reflected). A formula
    /// change mints a new version before shipping; old rows are
    /// never reinterpreted. Pre-CT rows backfill to 1 — they were
    /// all computed by this formula.</summary>
    public const int CurrentVersion = 1;

    /// <summary>CT-03: merchant disclosure wording version stamped
    /// on every consent record. Bump when the approved wording
    /// changes so a consent always names the words shown.</summary>
    public const int DisclosureVersion = 1;
}

/// <summary>Consent-record kinds (CT-03). TrialStart = merchant
/// acknowledged the effective-rate disclosure at trial grant;
/// MerchantAcknowledgement = acknowledged from the commission
/// surface / rate-change notice outside that moment.
/// Enablement is RESERVED vocabulary only (fix cycle 1 explicit
/// scope): platform Live enablement is a platform act and can
/// never record merchant consent on the merchant's behalf, so
/// there is deliberately no enablement consent caller and the
/// tenant endpoint refuses the kind. Readiness surfaces a
/// missing/stale acknowledgement as NoConsent instead.</summary>
public static class CommissionDisclosureKinds
{
    public const string TrialStart = "TrialStart";
    public const string Enablement = "Enablement";
    public const string MerchantAcknowledgement = "MerchantAcknowledgement";
}

/// <summary>One recorded disclosure/consent (CT-03): the rate and
/// source that were shown, the wording version, and who
/// acknowledged. RatePercent is null exactly when no rate resolved
/// at disclosure time (the missing-rate warning was shown instead —
/// never a fake zero).</summary>
public sealed record CommissionDisclosureDto(
    Guid Id, Guid TenantId, Guid? SubscriptionId, string Kind,
    int DisclosureVersion, decimal? RatePercent, string? RateSource,
    string? EnablementMode, string DisclosureText,
    Guid? ActorId, DateTime CreatedAtUtc,
    string BranchRatesSnapshot = "");

/// <summary>One branch special rate in a disclosure (fix cycle 1
/// P1-2): the branch leg that overrides the shop-level rate for
/// that branch's orders. BranchName is Integration-composed from
/// Store facts; the service leaves it null.</summary>
public sealed record CommissionBranchRateDto(
    Guid BranchId, string? BranchName, decimal RatePercent);

/// <summary>Tenant consent write (CT-03): the merchant acknowledges
/// the disclosure the server currently derives for their shop. The
/// client sends only the kind; rate/source/text are server-derived
/// at record time so a client can never record words or a rate it
/// invented.</summary>
public sealed record RecordCommissionDisclosureRequest(string Kind);

/// <summary>The disclosure as the merchant must see it now (CT-03,
/// fix cycle 1 P1-2): shop-level effective rate + source (Missing
/// = null rate, never fake zero), every branch special rate that
/// overrides it for that branch, the approved plain-words text,
/// and consent BOUND to what is shown now — ConsentRecorded is
/// true only when the latest acknowledgement names this exact
/// rate + source + branch-rate set + wording version. A rate
/// change (including missing → set) therefore flips
/// NeedsReacknowledgement with the previously acknowledged
/// rate/source named, so the merchant is re-asked instead of the
/// old consent silently covering new terms. EnablementMode is
/// None | ShadowHidden | Live — shadow is never labelled.</summary>
public sealed record TenantCommissionDisclosureDto(
    decimal? EffectiveRatePercent, string EffectiveRateSource,
    string DisclosureText, int DisclosureVersion,
    bool ConsentRecorded, DateTime? ConsentRecordedAtUtc,
    string EnablementMode, bool IsTrialing,
    IReadOnlyList<CommissionBranchRateDto>? BranchRates = null,
    bool NeedsReacknowledgement = false,
    decimal? ConsentRatePercent = null,
    string? ConsentRateSource = null,
    bool HasAnyConsent = false);

/// <summary>One shop on the trial-start activation list (CT-04):
/// a trialling (or trial-eligible pending) shop with its effective
/// rate resolution, enablement mode, consent state and the plain
/// blockers that must clear before its first trial order could
/// accrue. MissingRate shops are listed BEFORE any enablement so
/// mass exceptions cannot result from switching shops on blind.
/// TenantName is Integration-composed; the service leaves it null.</summary>
public sealed record CommissionTrialActivationRowDto(
    Guid TenantId, string? TenantName, Guid? SubscriptionId,
    string SubscriptionStatus, DateTime? TrialEndsAtUtc,
    decimal? EffectiveRatePercent, string EffectiveRateSource,
    string EnablementMode, bool ConsentRecorded,
    IReadOnlyList<string> Blockers, bool Ready,
    string? PlanName = null, DateTime? TrialStartedAtUtc = null,
    IReadOnlyList<CommissionBranchRateDto>? BranchRates = null,
    bool DisclosureReady = false);

/// <summary>Trial-start activation readiness (CT-04): every
/// trialling shop plus the missing-rate subset counted separately.
/// Ready means NO blockers at all (rate resolves + bound consent
/// + Live interval + flag on for the shop) — fix cycle 1: it must
/// never read Ready beside a blocker list. DisclosureReady is the
/// narrower rate + bound-consent leg. Neither enables anything;
/// this read changes nothing.</summary>
public sealed record CommissionTrialActivationDto(
    IReadOnlyList<CommissionTrialActivationRowDto> Rows,
    int MissingRateCount, int ReadyCount, bool FlagOnForAny,
    DateTime GeneratedAtUtc = default, int DisclosureReadyCount = 0);

/// <summary>Platform money dashboard (CT-06): server aggregates
/// over live (non-shadow) rows only. Trial vs non-trial split comes
/// from the CT-02 snapshot, so it stays reconstructable forever.
/// Payable/paid/outstanding read the Purpose=Commission invoices;
/// adjustments split reversals vs manual net. ByStore/ByPlan rows
/// carry the same trial split. Export renders these exact
/// aggregates as CSV — screen and export cannot drift.</summary>
public sealed record CommissionDashboardDto(
    string Currency,
    decimal AccruedTrial, decimal AccruedNonTrial, decimal AccruedTotal,
    decimal StatementedTrial, decimal StatementedNonTrial,
    decimal UnstatementedTrial, decimal UnstatementedNonTrial,
    decimal ReversalTotal, decimal ManualAdjustmentNet,
    decimal InvoicedTotal, decimal PaidTotal, decimal OutstandingTotal,
    decimal OverdueTotal, int OpenExceptionCount,
    int StatementCount, int TenantCount,
    IReadOnlyList<CommissionDashboardStoreRowDto> ByStore,
    IReadOnlyList<CommissionDashboardPlanRowDto> ByPlan,
    IReadOnlyList<CommissionDashboardPeriodRowDto> ByPeriod,
    DateTime GeneratedAtUtc = default, int OverdueInvoiceCount = 0,
    int LiveTenantCount = 0, int TrialTenantCount = 0);

public sealed record CommissionDashboardStoreRowDto(
    Guid TenantId, string? TenantName,
    decimal AccruedTrial, decimal AccruedNonTrial,
    decimal Outstanding, int OrderCount,
    decimal Statemented = 0m);

public sealed record CommissionDashboardPlanRowDto(
    string PlanName, decimal AccruedTrial, decimal AccruedNonTrial,
    int OrderCount);

/// <summary>One statement-period bucket (by statement PeriodEnd
/// month, Asia/Karachi display is a client concern; the bucket key
/// is the UTC year-month of PeriodEndUtc).</summary>
public sealed record CommissionDashboardPeriodRowDto(
    string Period, decimal GrossCommission, decimal TrialGrossCommission,
    decimal PreCreditNet, int StatementCount,
    decimal NonTrialGrossCommission = 0m);

/// <summary>Platform commission reporting surface (CT-04/CT-06).
/// Reads require platform.subscriptions.manage OR
/// platform.commission.manage, re-checked in the service layer
/// (D-030), fail closed when actor/checker is absent. Aggregates
/// are server-computed over explicit predicates; shadow rows are
/// excluded from every money figure.</summary>
public interface ICommissionReportService
{
    Task<SubscriptionResult<CommissionDashboardDto>> GetDashboardAsync(
        CancellationToken ct = default);
    /// <summary>CSV of the dashboard aggregates (same computation,
    /// text rendering). Returns the file body; the endpoint sets
    /// content type/disposition.</summary>
    Task<SubscriptionResult<string>> ExportDashboardCsvAsync(
        CancellationToken ct = default);
    Task<SubscriptionResult<CommissionTrialActivationDto>>
        GetTrialActivationAsync(CancellationToken ct = default);
}
