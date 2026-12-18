namespace Dastarkhwan.Integration.Onboarding;

/// <summary>Requirement states (OB-03). Stable wire vocabulary.</summary>
public static class OnboardingRequirementStates
{
    public const string Satisfied = "satisfied";
    public const string Missing = "missing";
    /// <summary>Waiting on the platform (payment submitted, under review) —
    /// not the owner's move. Only ever shown to subscription.view holders;
    /// other members see the plan leg as plain missing.</summary>
    public const string PendingReview = "pending_review";
    /// <summary>The leg does not apply (delivery coverage while delivery
    /// is off). Never blocks setup-complete.</summary>
    public const string NotApplicable = "not_applicable";
    /// <summary>A predecessor leg is missing (or the tenant itself is
    /// suspended/archived/pending), so this leg cannot be satisfied yet.
    /// nextStep skips to the predecessor.</summary>
    public const string Blocked = "blocked";
}

/// <summary>Readiness scope (OB-03): tenant = the caller may see the whole
/// store picture; branch_partial = only their authorized branches are
/// listed and the store-wide verdicts are null (unknown), never a false
/// store-wide answer.</summary>
public static class OnboardingReadinessScopes
{
    public const string Tenant = "tenant";
    public const string BranchPartial = "branch_partial";
}

/// <summary>One ordered setup requirement (OB-03): stable key, state,
/// plain-words label, the structured missing codes behind a missing leg
/// (Store completeness codes / catalog publish codes), and an optional
/// plain detail. Clients render from key/state/codes — never parse prose.</summary>
public sealed record OnboardingRequirement(
    string Key, string State, string Label,
    IReadOnlyList<string> MissingCodes, string? Detail = null);

/// <summary>A non-blocking advisory (OB-03): warnings NEVER flip
/// setup-complete (unpublished changes while live, no logo, a shadowed
/// menu, another branch incomplete, delivery coverage broken on a branch
/// that trades through other channels).</summary>
public sealed record OnboardingReadinessWarning(string Code, string Message);

/// <summary>The plan leg, permission-shaped (OB-03): every member sees
/// entitled + effective status (the operations-entitled precedent); the
/// billing detail (state, outstanding, pending-review) is present only
/// for subscription.view holders and null otherwise.</summary>
public sealed record OnboardingPlanReadiness(
    bool Entitled, string? EffectiveStatus,
    string? State = null, bool? InvoiceOutstanding = null, bool? PaymentPendingReview = null);

/// <summary>One channel's trading verdict for the main branch: configured
/// and open-now are shop facts; eligible is their AND with entitlement
/// (the entitlement leg itself is not projected — the plan leg carries
/// it). Delivery eligibility additionally requires coverage, which the
/// composer folds in: a delivery channel without a defined area reads
/// not eligible here even though the raw eligibility verdict says open.</summary>
public sealed record OnboardingChannelReadiness(
    string Channel, bool Configured, bool IsOpen, bool IsEligible);

/// <summary>One branch the caller may see, with its missing completeness
/// codes. Channels are populated for the main branch only.</summary>
public sealed record OnboardingBranchReadiness(
    Guid BranchId, string Name, bool IsMain, string Status,
    IReadOnlyList<string> MissingCodes,
    IReadOnlyList<OnboardingChannelReadiness>? Channels = null);

/// <summary>
/// The derived readiness composition (OB-03): computed fresh per request
/// from module data — no persisted progress, no stored step, no trusted
/// client state. SetupComplete (every mandatory requirement satisfied;
/// activation not implied) and TradingNow (setup-complete AND store/branch
/// active, public, a channel eligible at this instant) are separate
/// verdicts: closed at night never un-completes setup. Both are null in
/// branch_partial scope. NextStep is the first requirement (in the
/// ordered list) in missing/pending_review state, skipping
/// ordering.eligible (a trading fact — closed at night is not a setup
/// step) and a non-blocking delivery-coverage gap (a warning). It
/// therefore points at the activation legs (store.active, then
/// branch.active, then storefront.visible) when setup is complete but
/// the shop is not yet open, and is null only when no such requirement
/// remains, a tenant-level blocker stops everything, or — in
/// branch_partial scope — the next step is a main-branch leg the caller
/// cannot see.
/// </summary>
public sealed record OnboardingReadiness(
    Guid? TenantId,
    string? TenantStatus,
    string Scope,
    bool? SetupComplete,
    bool? TradingNow,
    string? NextStep,
    IReadOnlyList<OnboardingRequirement> Requirements,
    IReadOnlyList<OnboardingReadinessWarning> Warnings,
    OnboardingPlanReadiness? Plan,
    IReadOnlyList<OnboardingBranchReadiness> Branches);
