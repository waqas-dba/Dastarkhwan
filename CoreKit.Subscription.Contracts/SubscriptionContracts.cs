namespace CoreKit.Subscription.Contracts;

public enum SubscriptionStatus { Pending, Trialing, Active, PastDue, Suspended, Expired, Cancelled }
public enum BillingCycle { Monthly, Annual }
public enum PlanStatus { Draft, Published, Inactive, Archived }
public enum PlanVisibility { Public, Private }
public enum EntitlementType { Boolean, Numeric }
public enum InvoiceStatus { Draft, Issued, Paid, Overdue, Void }
public enum ManualPaymentStatus { PendingReview, Approved, Rejected, Expired, Withdrawn, Voided }
/// <summary>The controlled vocabulary of payment methods (D-037). Tenants may submit
/// BankTransfer, JazzCash and Easypaisa; Cash is operator-only — it is recorded by the
/// platform admin through RecordCashPaymentAsync and can never be tenant-submitted.
/// The canonical enum name is what gets stored on the payment row, so the (method,
/// reference) uniqueness rule (D-031) always compares one spelling per method.</summary>
public enum PaymentMethod { BankTransfer, JazzCash, Easypaisa, Cash }
/// <summary>How a subscription-billing payment entered the system. There is
/// no online payment or gateway path (D-149): tenants submit evidence of a
/// manual transfer/wallet payment for operator verification, or an operator
/// records cash. Gateway is retained only so any historical stored value
/// remains readable; no code path creates it.</summary>
public enum PaymentSource { TenantSubmitted, PlatformRecorded, Gateway }

/// <summary>One entitlement value. Source is an OUTPUT-only marker (D-146C):
/// projections stamp "Plan" or "Override" so a reader can tell a plan value
/// from a tenant override without re-deriving it; it is ignored on input
/// (write paths map the value fields explicitly and never persist Source).</summary>
public sealed record EntitlementInput(string FeatureKey, bool? BooleanValue = null, decimal? NumericValue = null, bool Unlimited = false,
    string? Source = null,
    // Lane D (2026-12-10): OUTPUT-only feature display name, stamped by
    // projections from the feature catalogue so pricing/tenant screens can
    // show the words the owner typed on the Features page instead of
    // deriving a label from the key. Ignored on input, like Source.
    // OB-10: when the catalogue name is blank or is the raw key itself,
    // projections stamp the registry's plain name instead, and Unit/Type
    // ride along (catalogue first, registry fallback) so plan cards
    // render plain words with NO client-side key mapping.
    string? FeatureName = null,
    string? Unit = null,
    EntitlementType? Type = null);

/// <summary>The Source vocabulary for <see cref="EntitlementInput"/> and
/// <see cref="EffectiveEntitlementDto"/> (D-146C).</summary>
public static class EntitlementSources
{
    public const string Plan = "Plan";
    public const string Override = "Override";
}
/// <summary>One catalogue feature. Mandatory (B2, 2026-12-11) is the flag the
/// platform plan designer already sends as <c>mandatory</c>: every plan version
/// that is published or assigned must include an active mandatory feature —
/// a Boolean switched on, a Numeric carrying a limit ABOVE 0 or unlimited
/// (a limit of 0 grants nothing, so it does not satisfy the mandate).
/// Drafts may
/// still be incomplete while they are being edited.</summary>
public sealed record FeatureInput(string Key, string Name, string? Description, EntitlementType Type, string? Unit = null, bool PubliclyDisplayed = true, bool UnlimitedAllowed = false, bool Mandatory = false);
/// <summary>Create a plan (T7, owner 2026-12-13): the plan CODE is
/// auto-generated server-side from Name (upper-case kebab slug, collision
/// suffix -2, -3, …) and is immutable thereafter — there is no code field
/// to type in the UI. Code stays in the contract, nullable and IGNORED,
/// purely for backward compatibility: older clients still sending a code
/// (and C# callers passing one positionally) keep working, a payload
/// omitting it binds null, and whatever value arrives never influences the
/// generated code. Existing plans keep their stored codes.</summary>
public sealed record CreatePlanRequest(string? Code, string Name, string? Description, PlanVisibility Visibility,
    int DisplayOrder, bool Recommended, decimal MonthlyPrice, decimal AnnualPrice, string Currency, int TrialDays,
    int GracePeriodDays, IReadOnlyList<EntitlementInput> Entitlements);
public sealed record UpdateDraftPlanRequest(string Name, string? Description, PlanVisibility Visibility,
    int DisplayOrder, bool Recommended, decimal MonthlyPrice, decimal AnnualPrice, string Currency, int TrialDays,
    int GracePeriodDays, IReadOnlyList<EntitlementInput> Entitlements);
/// <summary>Create a catalogue feature. Only keys the application
/// actually reads (<see cref="KnownEntitlementKeys"/>) can be created
/// (T6-01, owner 2026-12-13): an unknown/custom key is refused
/// unconditionally (subscription.feature_key_unknown) — it would enforce
/// nothing yet could be sold on a plan. AcknowledgeUnknownKey is retained
/// in the contract, IGNORED, only so older clients still sending it do
/// not break; it no longer permits anything.</summary>
public sealed record CreateFeatureRequest(FeatureInput Feature, bool AcknowledgeUnknownKey = false);
/// <summary>Edit a feature's display facts (Lane D): name, description,
/// unit, pricing visibility and unlimited-allowed. Key and kind are
/// immutable and therefore absent.</summary>
public sealed record UpdateFeatureRequest(string Name, string? Description, string? Unit = null,
    bool PubliclyDisplayed = true, bool UnlimitedAllowed = false, bool Mandatory = false,
    // Optional kind assertion: when sent it must equal the stored kind (and,
    // for a known key, the registry kind) or the edit is refused with
    // subscription.feature_kind_mismatch. Kind itself never changes.
    EntitlementType? Type = null);
public sealed record PublishPlanRequest(DateTime EffectiveAtUtc);
public sealed record PlanDto(Guid Id, string Code, string Name, string? Description, PlanVisibility Visibility,
    PlanStatus Status, int DisplayOrder, bool Recommended, Guid? PublishedVersionId, int? PublishedVersionNumber,
    decimal? MonthlyPrice, decimal? AnnualPrice, string? Currency, int? TrialDays, int? GracePeriodDays,
    IReadOnlyList<EntitlementInput> Entitlements, PlanVersionDto? DraftVersion = null,
    // Lane D: when the projected published version actually goes live, so
    // platform wording can distinguish "published, starts on X" from live.
    DateTime? PublishedVersionEffectiveAtUtc = null);
/// <summary>One plan using a feature (any version, draft included).</summary>
public sealed record FeaturePlanUsageDto(Guid PlanId, string Code, string Name);
/// <summary>One catalogue feature. The trailing usage fields are additive:
/// PlanUsageCount is the number of DISTINCT plans referencing the feature
/// in any version; PlanUsage names at most 10 of them (ordered by code);
/// OverrideUsageCount is the number of tenant subscription overrides
/// referencing it. A feature is deletable exactly when both counts are 0.
/// IsKnownKey marks a key the application actually reads
/// (<see cref="KnownEntitlementKeys"/>).</summary>
public sealed record FeatureDto(string Key, string Name, string? Description, EntitlementType Type, string? Unit,
    bool PubliclyDisplayed, bool UnlimitedAllowed, bool Active, bool Mandatory = false,
    int PlanUsageCount = 0, IReadOnlyList<FeaturePlanUsageDto>? PlanUsage = null,
    int OverrideUsageCount = 0, bool IsKnownKey = false);
/// <summary>One entitlement key the application code actually reads, with
/// the kind it must be created as, what it controls in plain English, and
/// the menu/module group it belongs to. Name is the plain display name
/// for pickers/pricing (T6-04: the registry, not each client, owns the
/// words — clients must never humanize the key), Unit the suggested unit
/// for a Numeric limit (null for Boolean), and UnlimitedAllowed the
/// suggested unlimited flag when the feature is created from this key.</summary>
public sealed record KnownEntitlementKeyDto(string Key, EntitlementType Type, string Purpose, string Group,
    string Name = "", string? Unit = null, bool UnlimitedAllowed = false);

/// <summary>
/// The single backend source of truth for entitlement keys consumed by
/// application code (audited 2026-12-11, extended 2026-12-20 and
/// 2026-12-21: every GetEntitlementAsync / HasFeatureAsync call site
/// resolves to one of these thirteen — twelve through Store's
/// StoreFeatureKeys constants (that class stays a literal mirror
/// because Store.Contracts references no other project by architecture
/// rule; a Store.Tests pin asserts the two never drift) plus
/// notifications.push_alerts, read by the Notifications module and
/// deliberately not Store's. Feature creation
/// validates against this registry: a known key created with the wrong
/// kind is refused, and an unknown key is refused unconditionally
/// (T6-01). Adding a key here without code that reads it, or code
/// that reads a key absent here, breaks the contract this registry states.
/// </summary>
public static class KnownEntitlementKeys
{
    public const string StoreMaxBranches = "store.max_branches";
    public const string OrderingDineIn = "ordering.dine_in";
    public const string OrderingTakeaway = "ordering.takeaway";
    public const string OrderingWhatsApp = "ordering.whatsapp";
    public const string OrderingDelivery = "ordering.delivery";
    public const string StoreDigitalMenu = "store.digital_menu";
    public const string StorefrontCustomization = "storefront.customization";
    public const string StoreCustomDomain = "store.custom_domain";
    public const string StoreMaxEmployeesPerBranch = "store.max_employees_per_branch";
    public const string DeliveryMaxZonesPerBranch = "delivery.max_zones_per_branch";
    public const string ReportsAdvanced = "reports.advanced";
    public const string CatalogDeals = "catalog.deals";
    public const string NotificationsPushAlerts = "notifications.push_alerts";

    // Plain names are the lane-13 matrix words the frontend already uses
    // for pricing/pickers; the two Numeric keys are counts, so their
    // suggested unit names the thing counted and unlimited is a sensible
    // creation default for both.
    public static IReadOnlyList<KnownEntitlementKeyDto> All { get; } = new[]
    {
        new KnownEntitlementKeyDto(StoreMaxBranches, EntitlementType.Numeric,
            "Maximum number of branches the business may have open at once.", "Store",
            "Branches", "branches", UnlimitedAllowed: true),
        new KnownEntitlementKeyDto(StoreDigitalMenu, EntitlementType.Boolean,
            "Shows the business's digital menu on its public store page.", "Store",
            "Online menu for customers"),
        new KnownEntitlementKeyDto(OrderingDineIn, EntitlementType.Boolean,
            "Allows dine-in ordering at the business's tables.", "Ordering",
            "Dine-in ordering (at the table)"),
        new KnownEntitlementKeyDto(OrderingTakeaway, EntitlementType.Boolean,
            "Allows takeaway (pickup) ordering.", "Ordering",
            "Takeaway ordering"),
        new KnownEntitlementKeyDto(OrderingWhatsApp, EntitlementType.Boolean,
            "Allows ordering through WhatsApp.", "Ordering",
            "WhatsApp ordering"),
        new KnownEntitlementKeyDto(OrderingDelivery, EntitlementType.Boolean,
            "Allows delivery ordering.", "Ordering",
            "Delivery ordering"),
        new KnownEntitlementKeyDto(StorefrontCustomization, EntitlementType.Boolean,
            "Allows customizing the public storefront's theme and colours.", "Storefront",
            "Shop page colours and style"),
        new KnownEntitlementKeyDto(StoreCustomDomain, EntitlementType.Boolean,
            "Allows serving the public storefront on the business's own verified domain.", "Store",
            "Your own web address"),
        new KnownEntitlementKeyDto(StoreMaxEmployeesPerBranch, EntitlementType.Numeric,
            "Maximum number of employees who may be assigned to each branch.", "Store",
            "Employees per branch", "employees", UnlimitedAllowed: true),
        new KnownEntitlementKeyDto(DeliveryMaxZonesPerBranch, EntitlementType.Numeric,
            "Maximum number of delivery areas each branch may have. Areas already saved keep working if a plan lowers this.", "Ordering",
            "Delivery areas per branch", "delivery areas", UnlimitedAllowed: true),
        // Owner 2026-12-20: the two added keys. Definition only — no
        // plan values are invented in code; the platform creates the
        // features and sets explicit values per plan (launch
        // readiness prompts until then). Absent/off fails closed.
        new KnownEntitlementKeyDto(ReportsAdvanced, EntitlementType.Boolean,
            "Allows the detailed sales reports (daily, branches, payment methods, top products, staff activity). The basic summary and exporting your own orders stay available on every plan.", "Reports",
            "Advanced reports"),
        new KnownEntitlementKeyDto(CatalogDeals, EntitlementType.Boolean,
            "Allows creating and publishing new deals (bundle offers). Deals already created keep working — they can be viewed, edited, turned off and deleted — if a plan lowers this.", "Catalog",
            "Deals (bundle offers)"),
        // Owner 2026-12-21: phone push alerts. Definition only — no
        // plan values are invented in code and nothing seeds true;
        // the platform creates the feature and sets explicit values
        // per plan. Absent/off fails closed for ALL business push
        // categories (orders, billing, security) at send time;
        // in-app Alerts keep working on every plan.
        new KnownEntitlementKeyDto(NotificationsPushAlerts, EntitlementType.Boolean,
            "Allows phone alerts for new orders, plan and payment reminders, and account safety alerts. Alerts inside the app keep working without it.",
            "Notifications",
            "Phone alerts"),
    };

    private static readonly IReadOnlyDictionary<string, KnownEntitlementKeyDto> ByKey =
        All.ToDictionary(x => x.Key, StringComparer.Ordinal);

    public static bool IsKnown(string? key)
        => key is not null && ByKey.ContainsKey(key.Trim().ToLowerInvariant());

    public static bool TryGet(string? key, out KnownEntitlementKeyDto known)
    {
        known = null!;
        return key is not null && ByKey.TryGetValue(key.Trim().ToLowerInvariant(), out known!);
    }
}
public sealed record PlanVersionDto(Guid Id, int VersionNumber, string Name, PlanStatus Status,
    decimal MonthlyPrice, decimal AnnualPrice, string Currency, int TrialDays, int GracePeriodDays,
    DateTime? EffectiveAtUtc, IReadOnlyList<EntitlementInput> Entitlements);
/// <summary>One subscription episode. The trailing fields are additive
/// (D-146C): TenantName is composed by the Integration endpoint layer from
/// Tenant's contract (Subscription never resolves tenant names, mirroring
/// DuePaymentDto.OwnerWhatsAppUrl) and stays null on service-only rows and
/// mutation responses; the Pending* fields project the model's pending
/// plan-change markers — PendingPlanChangeStatus is "Pending" exactly when a
/// change is recorded (the model holds no other status), else null, and
/// PendingPlanName is the target version's name snapshot. TrialAlreadyUsed
/// (B3, 2026-12-11) tells the truth the trial-once rule used to hide: this
/// tenant had already consumed a plan-default trial in an EARLIER episode
/// than this one, so a default trial on this episode was zeroed (an explicit
/// platform-granted trial is the audited exception, D-027). It is false for
/// the episode that itself first trialled, so a Pending row with
/// TrialAlreadyUsed on a plan with trial days reads exactly as "no trial —
/// already used". PendingPlanId (2026-12-16, additive) is the pending
/// target version's owning plan id — the stable identity readers match a
/// scheduled change against, where PendingPlanName is only a display
/// snapshot (two plans can share a name, and a cycle-only change targets
/// the current plan itself); null exactly when no change is pending.
/// CancellationReason (2026-12-16, additive) projects the stored reason
/// recorded with a scheduled/performed cancellation (cleaned, max 500);
/// null when none was given or the cancellation was undone.</summary>
public sealed record SubscriptionSummaryDto(Guid Id, Guid TenantId, Guid PlanId, Guid PlanVersionId, string PlanName,
    int PlanVersion, SubscriptionStatus Status, BillingCycle BillingCycle, decimal AgreedPrice, string Currency,
    DateTime StartsAtUtc, DateTime? CurrentPeriodEndsAtUtc, DateTime? TrialEndsAtUtc, DateTime? GraceEndsAtUtc,
    int GraceExtensionDays, DateTime? CancelAtUtc, IReadOnlyList<EntitlementInput> Entitlements,
    string? TenantName = null,
    Guid? PendingPlanVersionId = null, string? PendingPlanName = null,
    BillingCycle? PendingBillingCycle = null, DateTime? PendingChangeAtUtc = null,
    DateTime? PendingChangeRequestedAtUtc = null, string? PendingPlanChangeStatus = null,
    bool TrialAlreadyUsed = false,
    // Audit B-07 (additive): the entitlement reader's effective status at
    // read time, which can differ from the stored Status between period/
    // grace end and the next lifecycle sweep.
    SubscriptionStatus? EffectiveStatus = null,
    // Plan & Bills follow-ups (2026-12-16, additive): see the summary above.
    Guid? PendingPlanId = null, string? CancellationReason = null);
// MVP-18 recorded default: trial is OPT-IN (D-146F no auto-trial);
// an untouched choice never starts a trial.
/// <summary>MVP-19: platform attention counts (pending/ageing payments,
/// overdue dues, trial/grace ending in 7 days, active renewals due in
/// 7 days, suspended).</summary>
public sealed record PlatformAttentionDto(int PendingPayments, int AgeingPendingPayments,
    int OverdueDues, int TrialOrGraceEndingSoon, int ActiveRenewalsDueSoon, int Suspended);

/// <summary>One currency's money total. Totals are NEVER summed across
/// currencies — each currency is its own line, always.</summary>
public sealed record CurrencyTotalDto(string Currency, decimal Amount);

/// <summary>MVP readiness MVP-05: platform business stock counts +
/// period money aggregates, computed server-side. Definitions are part
/// of the contract so the UI can label them plainly:
/// Active = effective status Active (paid period running);
/// Paying = effective Active or PastDue-in-grace with an agreed price
/// above zero (a paying customer, including one inside grace);
/// Trial = effective Trialing; PastDue = effective PastDue (grace);
/// SuspendedSubscriptions = subscription status Suspended — distinct
/// from a suspended TENANT/business, which the tenants surface counts;
/// the overview labels both. Invoiced/Collected cover the trailing
/// PeriodDays window ending at GeneratedAtUtc, grouped by currency;
/// Outstanding is all open dues (Issued/Overdue, Total-Paid) by
/// currency. No MRR: plan prices are owner-confirmed data, and a
/// derived MRR on unconfirmed prices would be fake precision.</summary>
public sealed record PlatformOverviewDto(
    int ActiveSubscriptions, int PayingSubscriptions, int TrialSubscriptions,
    int PastDueSubscriptions, int SuspendedSubscriptions, int PendingSubscriptions,
    int PeriodDays, DateTime GeneratedAtUtc,
    IReadOnlyList<CurrencyTotalDto> InvoicedByCurrency,
    IReadOnlyList<CurrencyTotalDto> CollectedByCurrency,
    IReadOnlyList<CurrencyTotalDto> OutstandingByCurrency);

public sealed record TenantPlanRequest(Guid PlanVersionId, BillingCycle BillingCycle, bool StartTrial = false);
public sealed record AssignSubscriptionRequest(Guid TenantId, Guid PlanVersionId, BillingCycle BillingCycle,
    DateTime? StartsAtUtc = null, int? TrialDays = null, decimal? AgreedPrice = null, string? Reason = null,
    IReadOnlyList<EntitlementInput>? Overrides = null);
public sealed record CustomSubscriptionAgreementRequest(Guid PlanVersionId, BillingCycle BillingCycle,
    DateTime? StartsAtUtc = null, int? TrialDays = null, decimal? AgreedPrice = null, string? Reason = null,
    IReadOnlyList<EntitlementInput>? Overrides = null);
public sealed record ChangePlanRequest(Guid PlanVersionId, BillingCycle BillingCycle, bool AtNextRenewal = true, string? Reason = null);
public sealed record CancelSubscriptionRequest(bool AtPeriodEnd = true, string? Reason = null);
/// <summary>Review R3 (M-4): ForceDowngrade is the platform operator's
/// recorded escape hatch for SetOverrides reductions below current usage
/// (e.g. a tenant who must be cut off now). It requires a Reason and is
/// audited as a forced downgrade; tenant plan changes can never force.</summary>
public sealed record ChangeSubscriptionRequest(string? Reason = null, bool ForceDowngrade = false);
public sealed record SetSubscriptionOverridesRequest(IReadOnlyList<EntitlementInput> Overrides, string? Reason = null,
    bool ForceDowngrade = false);
public sealed record SubmitManualPaymentRequest(Guid InvoiceId, string Method, string Reference, DateTime PaidAtUtc,
    decimal Amount, string? Remarks, string IdempotencyKey,
    // D-1xx (completion program): the optional payment-proof URL — the tenant
    // uploads the transfer receipt first (POST /media/upload, purpose
    // payment-proof) and submits the returned URL here; it is stored on the
    // payment row and exposed on the platform review queue so the operator
    // can open the proof while verifying. URL-shaped and length-capped by
    // SubmitManualPaymentRequestValidator.
    string? ProofUrl = null);
public sealed record VerifyManualPaymentRequest(string? Reason = null);
/// <summary>Platform operator recording cash received in person against a tenant's open
/// invoice (D-029). The method is fixed to Cash by the endpoint; Note is the operator's
/// optional note, kept on the payment as its remarks.</summary>
public sealed record RecordCashPaymentRequest(Guid InvoiceId, decimal Amount, string? Note = null);
/// <summary>Platform owner extending one tenant's subscription grace period (D-041) —
/// per-store under the one-tenant-one-store model. AdditionalDays (1–90) accumulates on
/// the subscription and, when the subscription is already in grace, shifts its grace end
/// by the same amount; granted to an expired subscription it revives the subscription
/// into grace for the granted days. Reason is required and is recorded on the audit
/// entry.</summary>
public sealed record ExtendGracePeriodRequest(int AdditionalDays, string Reason);
public sealed record InvoiceLineDto(string Description, decimal Quantity, decimal UnitPrice, decimal Amount);
public sealed record InvoiceDto(Guid Id, string Number, Guid SubscriptionId, DateTime IssuedAtUtc, DateTime DueAtUtc,
    DateTime PeriodStartUtc, DateTime PeriodEndUtc, string Currency, decimal Subtotal, decimal Total, decimal Paid,
    decimal Outstanding, InvoiceStatus Status, IReadOnlyList<InvoiceLineDto> Lines);
/// <summary>One open invoice on the platform payments-due report (D-040): what a tenant
/// still owes the platform, across all tenants, most overdue first. AmountDue is
/// Total − Paid; IsOverdue and DaysOverdue are evaluated against the due date at query
/// time (DaysOverdue is 0 when the invoice is not yet due). OwnerWhatsAppUrl (D-044)
/// is the platform owner's one-click manual WhatsApp share for this due — a wa.me
/// click-to-chat URL with the reminder prefilled — composed by the Integration
/// endpoint layer from the tenant owner's phone; Subscription itself never resolves
/// phone numbers and never sets it, so it stays null on the service's own rows.</summary>
public sealed record DuePaymentDto(Guid TenantId, Guid InvoiceId, string InvoiceNumber, string Purpose,
    DateTime IssuedAtUtc, DateTime DueAtUtc, string Currency, decimal Total, decimal Paid,
    decimal AmountDue, bool IsOverdue, int DaysOverdue,
    string? OwnerWhatsAppUrl = null,
    // D-146C: composed by the Integration endpoint layer from Tenant's
    // contract, like OwnerWhatsAppUrl; null on the service's own rows.
    string? TenantName = null);
/// <summary>One row of the tenant's portal alert inbox (D-044): the in-portal copy of a
/// D-043 payment alert, persisted when the alert was raised. DaysRemaining is the value
/// computed at creation, not a live countdown; IsRead follows ReadAtUtc.</summary>
public sealed record TenantAlertDto(Guid Id, SubscriptionAlertKind Kind, string PlanName, string? InvoiceNumber,
    decimal AmountDue, string Currency, DateTime PeriodStartUtc, DateTime PeriodEndUtc,
    DateTime? GraceEndsAtUtc, int? DaysRemaining, DateTime CreatedAtUtc, bool IsRead, DateTime? ReadAtUtc);
/// <summary>TenantId, InvoiceNumber and PlanName are populated on operator-facing views
/// (the pending-review queue, a recorded cash payment) so an operator can tell whose
/// payment it is (G-1); tenant-facing lists leave them null.</summary>
public sealed record ManualPaymentDto(Guid Id, Guid InvoiceId, decimal Amount, string Currency, string Method,
    string Reference, DateTime PaidAtUtc, ManualPaymentStatus Status, DateTime SubmittedAtUtc, string? Remarks,
    PaymentSource Source = PaymentSource.TenantSubmitted,
    Guid? TenantId = null, string? InvoiceNumber = null, string? PlanName = null,
    string? RejectionReason = null,
    // D-1xx (completion program): the tenant-submitted payment-proof URL,
    // appended — populated on tenant submissions that carried one and on the
    // platform pending-review queue (the operator's proof link); null for
    // operator-recorded cash and legacy rows.
    string? ProofUrl = null,
    // D-146C: composed by the Integration endpoint layer from Tenant's
    // contract on operator-facing views; null elsewhere.
    string? TenantName = null,
    // MVP-05 pending-queue truth, appended: the subscription's status,
    // the invoice total/still-owed (so partial and overpayments are
    // plain before verifying), and the named next step when approval
    // cannot settle yet — a payment never sits pending unexplained.
    SubscriptionStatus? SubscriptionStatus = null,
    decimal? InvoiceTotal = null, decimal? InvoiceOutstanding = null,
    string? NextStep = null);
/// <summary>Platform-maintained instructions telling tenants how to pay by a given method
/// (account title/number for a transfer, wallet number for JazzCash/Easypaisa). One row
/// per method; Method carries the canonical PaymentMethod name (D-037).</summary>
public sealed record PaymentInstructionDto(Guid Id, string Method, string AccountTitle, string AccountNumber,
    string? Instructions, bool Active, DateTime UpdatedAtUtc);
public sealed record UpsertPaymentInstructionRequest(string Method, string AccountTitle, string AccountNumber,
    string? Instructions, bool Active = true);

/// <summary>One plain pass/fail line of the launch-data readiness check
/// (MVP-01 / OB-13 checker): Code is stable for clients/tests, Title and
/// Detail are plain words for the platform admin — Detail names exactly
/// what is missing or still placeholder, never a guessed value.
/// Warning=true marks a non-blocking line (Passed stays false — the
/// thing really is missing — but Ready ignores it: e.g. a second payment
/// method switched off while another is active). AcknowledgePlanCode is
/// set only on an unacknowledged placeholder-price line: the platform
/// admin may confirm those seed prices ARE the real prices via
/// AcknowledgePlanPricesAsync instead of publishing a different price.</summary>
public sealed record LaunchCheckDto(string Code, string Title, bool Passed, string Detail,
    bool Warning = false, string? AcknowledgePlanCode = null);

/// <summary>Launch-data completeness verdict (MVP-01 / OB-13):
/// whether the seeded catalogue a fresh tenant would buy is actually
/// usable — features, published public plans with every known entitlement
/// key explicitly set, prices confirmed real (not unacknowledged
/// placeholders), and at least one active payment method (further
/// methods are warnings). Ready is true when every non-warning check
/// passed. Support contacts live in the frontend site config, so the
/// client appends that leg; this DTO covers the backend-owned data only.</summary>
public sealed record LaunchReadinessDto(bool Ready, IReadOnlyList<LaunchCheckDto> Checks, DateTime CheckedAtUtc);
/// <summary>Source (D-146C) marks where the effective value came from:
/// EntitlementSources.Override when a tenant override supplied it, Plan when
/// the plan version did, null when nothing is configured.</summary>
public sealed record EffectiveEntitlementDto(string FeatureKey, EntitlementType Type, bool Configured,
    bool Unlimited, bool? BooleanValue, decimal? NumericValue, string? Source = null,
    // OB-10: plain display name + unit (catalogue first, registry
    // fallback) so current-entitlement screens need no key mapping.
    string? DisplayName = null, string? Unit = null,
    // MVP-04: the instant this answer stops being true on time alone
    // (period/grace/trial end incl. banked extension, or a scheduled
    // cancellation — whichever first). Null = no time bound known.
    // Consumers that cache MUST NOT serve the answer past this instant;
    // that is what bounds revocation at expiry instead of TTL luck.
    DateTime? ValidUntilUtc = null);
/// <summary>Non-billing operations gate (G-08): enough for staff/manager
/// surfaces to pre-gate plan-dependent work without subscription.view and
/// without exposing price, invoice or payment facts.</summary>
public sealed record OperationsEntitledDto(bool IsEntitled, SubscriptionStatus? EffectiveStatus,
    string ReasonCode, string Message);

/// <summary>Usage facts Subscription needs for safer downgrades (B-10).
/// Implemented in Integration over Store contracts; Subscription itself
/// never references Store. Null/unavailable fails closed for a reduction.</summary>
public sealed record SubscriptionUsageDto(int ActiveBranches, bool UsesDineIn, bool UsesTakeaway,
    bool UsesWhatsApp, bool UsesDelivery, bool UsesCustomDomain,
    // Q-02 (L1-11): published menu / published theme usages, kept in
    // their original positional slots. MVP-19 appended after them:
    // MaxEmployeesOnBranch -1 = unknown (fail closed on reduction
    // unless forced); zones/menu/storefront coarse usages from Store.
    // The downgrade guard ORs coarse + published signals.
    bool HasPublishedMenu = false, bool HasPublishedTheme = false,
    int MaxEmployeesOnBranch = -1, int MaxZonesOnBranch = 0,
    bool UsesDigitalMenu = false, bool UsesStorefrontCustomization = false);
public interface ISubscriptionUsagePort
{
    Task<SubscriptionUsageDto?> GetUsageAsync(Guid tenantId, CancellationToken ct = default);
}

public sealed record SubscriptionPage<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);
public sealed record SubscriptionAuditDto(Guid Id, Guid? TenantId, string Operation, string EntityType,
    string EntityId, Guid? ActorId, string? Reason, DateTime OccurredAtUtc,
    // B9 (UX-048): plain actor/tenant names, composed at the Integration
    // endpoint (Identity/Tenant facts Subscription never reads). Null
    // when unresolvable — the client falls back to the short id.
    string? ActorName = null, string? TenantName = null);

/// <summary>The TENANT projection of one subscription audit entry (D-127, B-18):
/// the platform <see cref="SubscriptionAuditDto"/> minus the platform-internal
/// fields — TenantId (redundant: the surface is already scoped to the caller's
/// own tenant) and ActorId (the platform operator's identity is platform-internal;
/// a tenant sees WHAT happened to their subscription and the recorded reason,
/// never which operator account did it).</summary>
public sealed record TenantSubscriptionAuditDto(Guid Id, string Operation, string EntityType,
    string EntityId, string? Reason, DateTime OccurredAtUtc);

/// <summary>OB-09: one field-level validation failure, additive beside the
/// failure's first-message detail. Field is the JSON (camelCase) name of the
/// caller's own input field ("" for a whole-form failure); Message is the
/// validator's plain words. The endpoint maps these into the canonical
/// problem's "errors" extension; existing clients reading only
/// errorCode/detail are unaffected.</summary>
public sealed record SubscriptionFieldError(string Field, string Message);

public sealed record SubscriptionFailure(string Code, string Message, int HttpStatus,
    IReadOnlyList<SubscriptionFieldError>? FieldErrors = null);

public sealed class SubscriptionResult<T>
{
    private SubscriptionResult(T? value, SubscriptionFailure? failure) { Value = value; Failure = failure; }
    public bool IsSuccess => Failure is null;
    public T? Value { get; }
    public SubscriptionFailure? Failure { get; }
    public static SubscriptionResult<T> Success(T value) => new(value, null);
    public static SubscriptionResult<T> Fail(string code, string message, int httpStatus = 400)
        => new(default, new SubscriptionFailure(code, message, httpStatus));
    /// <summary>OB-09: a validation failure carrying every field error;
    /// message stays the first error (first-error compatibility).</summary>
    public static SubscriptionResult<T> Fail(string code, string message, int httpStatus,
        IReadOnlyList<SubscriptionFieldError> fieldErrors)
        => new(default, new SubscriptionFailure(code, message, httpStatus, fieldErrors));
}

/// <summary>
/// Platform-administration subscription operations (D-032): plan and feature management,
/// assignment and lifecycle control of tenant agreements, payment verification and cash
/// recording, and the platform listings and audit history. Callers are the platform
/// endpoints, authorized against the platform scope.
/// <see cref="ListPlansAsync"/> also serves the anonymous public catalog endpoint with
/// <c>includePrivate: false</c> — the one deliberately dual-audience operation (D-030).
/// </summary>
public interface IPlatformSubscriptionService
{
    Task<SubscriptionResult<PlanDto>> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<PlanDto>> UpdateDraftAsync(Guid planId, UpdateDraftPlanRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<PlanDto>> CreateNextDraftAsync(Guid planId, CancellationToken ct = default);
    Task<SubscriptionResult<PlanDto>> PublishAsync(Guid planId, PublishPlanRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<PlanDto>> SetPlanStatusAsync(Guid planId, PlanStatus status, CancellationToken ct = default);
    Task<SubscriptionResult<FeatureDto>> CreateFeatureAsync(CreateFeatureRequest request, CancellationToken ct = default);
    // Default body keeps test fakes compiling; SubscriptionService implements it.
    Task<SubscriptionResult<FeatureDto>> UpdateFeatureAsync(string key, UpdateFeatureRequest request, CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<FeatureDto>.Fail("subscription.not_found", "Feature was not found.", 404));
    Task<SubscriptionResult<FeatureDto>> SetFeatureActiveAsync(string key, bool active, CancellationToken ct = default);
    Task<SubscriptionPage<PlanDto>> ListPlansAsync(bool includePrivate, int page, int pageSize, CancellationToken ct = default);
    /// <summary>Searchable plan list: search matches plan code or name
    /// (case-insensitive substring; null/blank = unfiltered).
    /// Default body keeps test fakes compiling; SubscriptionService
    /// implements the filtered query.</summary>
    Task<SubscriptionPage<PlanDto>> ListPlansAsync(bool includePrivate, int page, int pageSize, string? search, CancellationToken ct = default)
        => ListPlansAsync(includePrivate, page, pageSize, ct);
    /// <summary>The known-entitlement-key registry
    /// (<see cref="KnownEntitlementKeys"/>), platform-guarded in the
    /// service like the feature list it feeds.</summary>
    Task<SubscriptionResult<IReadOnlyList<KnownEntitlementKeyDto>>> ListKnownEntitlementKeysAsync(CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<IReadOnlyList<KnownEntitlementKeyDto>>.Success(KnownEntitlementKeys.All));
    Task<IReadOnlyList<PlanVersionDto>> ListPlanVersionsAsync(Guid planId, CancellationToken ct = default);
    /// <summary>
    /// The plan's CURRENT version (D-058): the newest published, already-effective
    /// version of the plan — the one version that may start a new agreement — or
    /// null when the plan has none right now (plan not published, every version
    /// unpublished, or the newest version not yet effective with no earlier one
    /// effective). This is the single source of the effective-version resolution
    /// rule: renewal resolves through the same determination internally, and
    /// cross-module orchestration (onboarding's trial auto-start) consumes it
    /// here instead of re-deriving it from the version list.
    /// </summary>
    Task<PlanVersionDto?> GetCurrentPlanVersionAsync(Guid planId, CancellationToken ct = default);
    Task<SubscriptionPage<FeatureDto>> ListFeaturesAsync(int page, int pageSize, CancellationToken ct = default);
    /// <summary>Searchable feature list: search matches key, name or
    /// description (case-insensitive substring; null/blank = unfiltered).
    /// Rows carry plan/override usage. Default body keeps test fakes
    /// compiling; SubscriptionService implements the filtered query.</summary>
    Task<SubscriptionPage<FeatureDto>> ListFeaturesAsync(int page, int pageSize, string? search, CancellationToken ct = default)
        => ListFeaturesAsync(page, pageSize, ct);
    /// <summary>One feature with usage, by key. Default body keeps test
    /// fakes compiling; SubscriptionService implements it.</summary>
    Task<SubscriptionResult<FeatureDto>> GetFeatureAsync(string key, CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<FeatureDto>.Fail("subscription.not_found", "Feature was not found.", 404));
    /// <summary>Deletes a feature outright, only when no plan version
    /// entitlement and no tenant override references it; otherwise
    /// subscription.feature_in_use (409) naming the usage. Distinct from
    /// deactivating (SetFeatureActiveAsync). Default body keeps test
    /// fakes compiling; SubscriptionService implements it.</summary>
    Task<SubscriptionResult<bool>> DeleteFeatureAsync(string key, CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<bool>.Fail("subscription.not_found", "Feature was not found.", 404));
    Task<SubscriptionResult<SubscriptionSummaryDto>> AssignAsync(AssignSubscriptionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionSummaryDto>> SetOverridesAsync(Guid tenantId, IReadOnlyList<EntitlementInput> overrides,
        ChangeSubscriptionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionSummaryDto>> SuspendAsync(Guid tenantId, ChangeSubscriptionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionSummaryDto>> ReactivateAsync(Guid tenantId, ChangeSubscriptionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionSummaryDto>> ExtendTrialAsync(Guid tenantId, int additionalDays, ChangeSubscriptionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionSummaryDto>> ExtendGracePeriodAsync(Guid tenantId, ExtendGracePeriodRequest request, CancellationToken ct = default);
    Task<SubscriptionPage<InvoiceDto>> ListInvoicesAsync(Guid tenantId, int page, int pageSize, CancellationToken ct = default);
    Task<SubscriptionResult<ManualPaymentDto>> VerifyPaymentAsync(Guid paymentId, bool approve, VerifyManualPaymentRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<ManualPaymentDto>> RecordCashPaymentAsync(Guid tenantId, RecordCashPaymentRequest request, CancellationToken ct = default);
    Task<SubscriptionPage<ManualPaymentDto>> ListPendingPaymentsAsync(int page, int pageSize, CancellationToken ct = default);
    /// <summary>MVP-19 platform attention summary: counts only, no
    /// fetch-all. Default body keeps fakes compiling.</summary>
    Task<SubscriptionResult<PlatformAttentionDto>> GetPlatformAttentionAsync(CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<PlatformAttentionDto>.Success(
            new PlatformAttentionDto(0, 0, 0, 0, 0, 0)));
    /// <summary>MVP-05 platform overview stock + money aggregates.
    /// Default body keeps fakes compiling; SubscriptionService
    /// implements the real aggregate.</summary>
    Task<SubscriptionResult<PlatformOverviewDto>> GetPlatformOverviewAsync(
        int periodDays = 30, CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<PlatformOverviewDto>.Fail(
            "subscription.not_found", "Platform overview is not available.", 404));
    Task<SubscriptionPage<DuePaymentDto>> ListDuePaymentsAsync(int page, int pageSize, CancellationToken ct = default);
    Task<SubscriptionResult<PaymentInstructionDto>> UpsertPaymentInstructionAsync(UpsertPaymentInstructionRequest request, CancellationToken ct = default);
    /// <summary>Deletes one payment instruction outright (D-146C) — distinct
    /// from hiding it (Active=false upsert). PlatformManage-guarded and
    /// audited like the upsert; 404 when the row does not exist.</summary>
    Task<SubscriptionResult<bool>> DeletePaymentInstructionAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<PaymentInstructionDto>> ListPaymentInstructionsAsync(CancellationToken ct = default);
    /// <summary>Launch-data readiness check (MVP-01 / OB-13), read-only and
    /// platform-guarded. Default body keeps test fakes compiling;
    /// SubscriptionService implements the real check.</summary>
    Task<SubscriptionResult<LaunchReadinessDto>> GetLaunchReadinessAsync(CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<LaunchReadinessDto>.Fail(
            "subscription.not_found", "Launch readiness is not available.", 404));
    /// <summary>Platform admin confirms a sellable plan's prices — still
    /// equal to the launch-pack placeholder seed pair — are the real,
    /// intended prices (MVP-01). Recorded in the audit log against the
    /// effective plan version; the price check then passes naming the
    /// acknowledgement. Idempotent. Returns the fresh readiness list.
    /// Default body keeps test fakes compiling.</summary>
    Task<SubscriptionResult<LaunchReadinessDto>> AcknowledgePlanPricesAsync(string planCode, CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<LaunchReadinessDto>.Fail(
            "subscription.not_found", "Launch readiness is not available.", 404));
    Task<SubscriptionPage<SubscriptionSummaryDto>> ListSubscriptionsAsync(Guid? tenantId, SubscriptionStatus? status, int page, int pageSize, CancellationToken ct = default);
    /// <summary>G-2: optional server-side sort ("endingSoon" orders by earliest
    /// trial/period end across all tenants). Default body keeps test fakes compiling.</summary>
    Task<SubscriptionPage<SubscriptionSummaryDto>> ListSubscriptionsAsync(Guid? tenantId, SubscriptionStatus? status, int page, int pageSize, string? sort, CancellationToken ct = default)
        => ListSubscriptionsAsync(tenantId, status, page, pageSize, ct);
    Task<SubscriptionPage<SubscriptionAuditDto>> ListAuditAsync(Guid? tenantId, int page, int pageSize, CancellationToken ct = default);
    /// <summary>B9 (UX-048): exact-operation filter. Default body keeps
    /// test fakes compiling; SubscriptionService implements the filter.</summary>
    Task<SubscriptionPage<SubscriptionAuditDto>> ListAuditAsync(Guid? tenantId, int page, int pageSize, string? operation, CancellationToken ct = default)
        => ListAuditAsync(tenantId, page, pageSize, ct);
}

/// <summary>
/// Tenant-facing subscription operations (D-032). Tenant identity is derived from trusted
/// context, never from the request: every method acts on the caller's own subscription,
/// invoices and payments.
/// </summary>
public interface ITenantSubscriptionService
{
    Task<SubscriptionResult<SubscriptionSummaryDto>> GetCurrentAsync(CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionSummaryDto>> RequestPlanAsync(TenantPlanRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionSummaryDto>> RequestChangeAsync(ChangePlanRequest request, CancellationToken ct = default);
    /// <summary>Cancels the caller's scheduled (pending) plan change before it
    /// applies (Plan &amp; Bills B1, owner-approved 2026-12-11): clears every
    /// pending-change marker on the current subscription, leaving status,
    /// period, price and entitlements untouched. No current subscription is
    /// subscription.not_found (404); a current subscription with no pending
    /// change is subscription.no_pending_change (409); a payment for the
    /// change's pre-issued bill awaiting review is
    /// subscription.payment_pending (409), and that bill already paid
    /// while the change is still pending (paid-but-unapplied, including a
    /// zero-price bill born Paid) is subscription.plan_change_paid (409)
    /// — the markers stay for support to reconcile. Audited as
    /// subscription.plan_change_cancelled. Default body keeps test fakes
    /// compiling; SubscriptionService implements it.</summary>
    Task<SubscriptionResult<SubscriptionSummaryDto>> CancelPendingPlanChangeAsync(CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<SubscriptionSummaryDto>.Fail(
            "subscription.not_found", "No current subscription was found.", 404));
    Task<SubscriptionResult<SubscriptionSummaryDto>> RequestCancellationAsync(CancelSubscriptionRequest request, CancellationToken ct = default);
    /// <summary>Undoes the caller's scheduled cancellation while it is still
    /// in the future (Plan &amp; Bills B2, owner-approved 2026-12-11): clears
    /// CancelAtUtc (and the recorded cancellation reason) so the subscription
    /// simply continues. No current subscription is subscription.not_found
    /// (404); no future scheduled cancellation — none recorded, or its date
    /// already reached — is subscription.no_scheduled_cancellation (409). A
    /// Cancelled/Expired episode is never resurrected. Audited as
    /// subscription.cancellation_undone. Default body keeps test fakes
    /// compiling; SubscriptionService implements it.</summary>
    Task<SubscriptionResult<SubscriptionSummaryDto>> UndoScheduledCancellationAsync(CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<SubscriptionSummaryDto>.Fail(
            "subscription.not_found", "No current subscription was found.", 404));
    Task<SubscriptionResult<InvoiceDto>> RenewAsync(CancellationToken ct = default);
    Task<SubscriptionPage<InvoiceDto>> ListTenantInvoicesAsync(int page, int pageSize, CancellationToken ct = default);
    Task<SubscriptionResult<InvoiceDto>> GetTenantInvoiceAsync(Guid invoiceId, CancellationToken ct = default);
    Task<SubscriptionResult<ManualPaymentDto>> SubmitPaymentAsync(SubmitManualPaymentRequest request, CancellationToken ct = default);
    /// <summary>Withdraws the caller's own PendingReview manual payment (B-05),
    /// releasing its reference for a corrected resubmission. Default body keeps
    /// test fakes compiling; SubscriptionService implements it.</summary>
    Task<SubscriptionResult<ManualPaymentDto>> WithdrawPaymentAsync(Guid paymentId, CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<ManualPaymentDto>.Fail("subscription.payment_not_found", "Payment was not found.", 404));
    /// <summary>Non-billing operations gate for any authenticated tenant
    /// member (G-08). Default body keeps test fakes compiling.</summary>
    Task<SubscriptionResult<OperationsEntitledDto>> GetOperationsEntitledAsync(CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<OperationsEntitledDto>.Success(
            new OperationsEntitledDto(false, null, "no_subscription", "No active plan was found.")));
    Task<SubscriptionPage<ManualPaymentDto>> ListTenantPaymentsAsync(int page, int pageSize, CancellationToken ct = default);
    Task<IReadOnlyList<PaymentInstructionDto>> ListTenantPaymentInstructionsAsync(CancellationToken ct = default);
    Task<SubscriptionPage<TenantAlertDto>> ListTenantAlertsAsync(int page, int pageSize, CancellationToken ct = default);
    Task<SubscriptionResult<int>> GetUnreadAlertCountAsync(CancellationToken ct = default);
    Task<SubscriptionResult<TenantAlertDto>> MarkAlertReadAsync(Guid alertId, CancellationToken ct = default);
    /// <summary>Mark every currently-unread tenant alert read in ONE call,
    /// returning how many were newly marked (Phase 2; mirrors the Orders
    /// inbox read-all so no client ever fans out per-alert POSTs against
    /// the tenant.write rate limit). Idempotent: a repeat call returns 0.
    /// This preserves the CURRENT shared tenant-wide read semantics and
    /// deliberately does not decide shared-vs-per-user (owner decision
    /// pending — see lane-d notes); if per-user reads are chosen, this
    /// operation's contract (count, idempotence) survives unchanged and
    /// only its storage leg changes. Default body keeps test fakes
    /// compiling; SubscriptionService implements it for real.</summary>
    Task<SubscriptionResult<int>> MarkAllAlertsReadAsync(CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<int>.Success(0));
    /// <summary>The caller's OWN subscription audit history (D-127, B-18),
    /// paged, newest first, projected without platform-internal fields
    /// (<see cref="TenantSubscriptionAuditDto"/>). Guard failure answers an
    /// empty page (the tenant list pattern).</summary>
    Task<SubscriptionPage<TenantSubscriptionAuditDto>> ListTenantAuditAsync(int page, int pageSize, CancellationToken ct = default);
    /// <summary>Every subscription episode the caller's tenant has ever held
    /// (D-127, B-18) — current and past (expired / cancelled / superseded)
    /// rows, newest first, paged. This is the tenant's own history surface:
    /// after a lapse the current-subscription read no longer answers, but the
    /// business's record of its episodes is retained and readable (D-127,
    /// B-16 data-retention leg). Guard failure answers an empty page.</summary>
    Task<SubscriptionPage<SubscriptionSummaryDto>> ListTenantSubscriptionHistoryAsync(int page, int pageSize, CancellationToken ct = default);
}

/// <summary>
/// The full subscription application surface: the union of
/// <see cref="IPlatformSubscriptionService"/> and <see cref="ITenantSubscriptionService"/>
/// (segregated in D-032). Retained so existing callers, registrations and tests keep
/// working unchanged; new callers should depend on the narrow interface for their audience.
/// </summary>
public interface ISubscriptionService : IPlatformSubscriptionService, ITenantSubscriptionService
{
}

/// <summary>The permission names Subscription operations are authorized against. They are the
/// same names the HTTP endpoints require; the service layer re-checks them (D-030) so a caller
/// that bypasses the endpoint layer gets nothing for free.</summary>
public static class SubscriptionPermissionNames
{
    /// <summary>Tenant scope: view the current subscription, invoices and payments.</summary>
    public const string View = "subscription.view";
    /// <summary>Tenant scope: request a plan, a plan change, a renewal or a cancellation,
    /// and cancel a pending plan change or undo a scheduled cancellation.</summary>
    public const string Manage = "subscription.manage";
    /// <summary>Tenant scope: submit a manual payment for review.</summary>
    public const string SubmitPayment = "subscription.payments.submit";
    /// <summary>Platform scope: manage plans, features and tenant agreements; verify payments.</summary>
    public const string PlatformManage = "platform.subscriptions.manage";
    /// <summary>Platform scope: read the subscription audit history.</summary>
    public const string PlatformAudit = "platform.subscriptions.audit";
    /// <summary>FeatureFlags-owned platform permission, named here
    /// only as the alternative reader of the known-entitlement-key
    /// registry: flag administration must see which entitlement keys
    /// exist without holding subscription management. It grants
    /// nothing else in this module.
    /// This restates FeatureFlagPermissionNames.Manage as a literal
    /// on purpose: contracts projects reference nothing and the
    /// module-boundary matrix allows FeatureFlags → Subscription.
    /// Contracts, never the reverse, so referencing the constant
    /// would create a module cycle. The two values are pinned equal
    /// by a FeatureFlags test; change them together.</summary>
    public const string FeatureFlagsManageAlternative = "platform.feature_flags.manage";
}

/// <summary>
/// Checks whether the current user holds a Subscription permission. Access is the authority
/// for permissions, so the implementation is provided by Access through Integration — the
/// Subscription module never references Access. Mirrors CoreKit.Tenant's
/// ITenantPermissionChecker, including the fail-closed contract: no user, no checker answer
/// or no permission all mean false.
/// </summary>
public interface ISubscriptionPermissionChecker
{
    Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default);

    /// <summary>
    /// Fresh permission check that bypasses the effective-access cache. Use for write
    /// operations so a permission just revoked is not still honored through a remembered copy.
    /// </summary>
    Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default);

    /// <summary>
    /// Checks whether the current user has a platform-level permission. Always answered
    /// against the fixed platform scope rather than the ambient request scope.
    /// Fail closed: no user, or no permission, means false.
    /// </summary>
    Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default);
}

/// <summary>The two lifecycle moments the tenant owner is alerted about (D-043).</summary>
public enum SubscriptionAlertKind
{
    /// <summary>A renewal invoice was issued and the subscription sits PastDue owing it.</summary>
    PaymentDue,

    /// <summary>A PastDue subscription's grace window closes within the reminder lead window, still unpaid.</summary>
    GraceEnding,

    // MVP-15 inbox completeness (appended; stored as strings).
    PaymentApproved,
    PaymentRejected,
    TrialEnding,
    PlanActive,
    SubscriptionExpired,
    SubscriptionSuspended
}

/// <summary>
/// The facts of one owner payment alert (D-043). Subscription decides WHEN an alert is
/// due and WHAT it factually says; the <see cref="ISubscriptionAlertSender"/>
/// implementation decides HOW it reaches the owner. The alert deliberately carries no
/// recipient address — Subscription never resolves emails — and no link: no tenant
/// billing page exists yet to link to.
/// </summary>
public sealed record SubscriptionAlert(
    Guid TenantId,
    SubscriptionAlertKind Kind,
    string PlanName,
    string InvoiceNumber,
    decimal AmountDue,
    string Currency,
    DateTime PeriodStartUtc,
    DateTime PeriodEndUtc,
    DateTime GraceEndsAtUtc,
    int DaysRemaining);

/// <summary>
/// Delivers a payment alert to a tenant's owner — the FUTURE automation seam
/// (D-044). Mirrors the <see cref="ISubscriptionPermissionChecker"/> port shape
/// (D-030): the port lives in Subscription.Contracts and an implementation would be
/// supplied by the composition (an Integration/Web bridge resolving the tenant's
/// owner through Tenant contracts and the owner's contact through Identity
/// contracts) — Subscription itself never resolves a recipient or talks to a
/// provider. No implementation is registered today by the owner's decision
/// (D-044): the guaranteed channel is the tenant portal inbox (TenantAlert), and
/// WhatsApp delivery is a manual share from the platform portal; automated
/// sending is deferred. Delivery is best-effort: an implementation reports
/// failure by throwing, and the lifecycle logs it and moves on; an alert never
/// fails billing.
/// </summary>
public interface ISubscriptionAlertSender
{
    Task SendAsync(SubscriptionAlert alert, CancellationToken ct = default);
}

/// <summary>One tenant-alert inbox row as the Notifications scan
/// sees it: identity and kind only — amount, invoice and plan facts
/// deliberately do not travel (push payloads carry none of them).</summary>
public sealed record TenantAlertScanDto(Guid Id, Guid TenantId,
    SubscriptionAlertKind Kind, DateTime CreatedAtUtc);

/// <summary>Trusted scan seam over the tenant alert inbox for push
/// fan-out (Notifications module, bridged in Integration).
/// Cross-tenant by design: the caller is the dispatch worker under
/// RLS system scope, never a tenant request. Rows strictly after
/// the (CreatedAtUtc, Id) cursor, oldest first, bounded by batch;
/// GetLatestCursorAsync is the deploy-time seed (newest row), so
/// first deploy never fans out history. This is the one billing
/// push path; ISubscriptionAlertSender above stays unimplemented
/// (no second send path).</summary>
public interface ITenantAlertScanReader
{
    Task<IReadOnlyList<TenantAlertScanDto>> ListSinceAsync(
        DateTime afterCreatedAtUtc, Guid afterId, int batch,
        CancellationToken ct = default);

    Task<(DateTime CreatedAtUtc, Guid Id)?> GetLatestCursorAsync(
        CancellationToken ct = default);
}

/// <summary>Server-side entitlement contract for consuming modules. Missing subscriptions and unknown keys deny access.</summary>
public interface ISubscriptionEntitlementReader
{
    Task<EffectiveEntitlementDto> GetEntitlementAsync(Guid tenantId, string featureKey, CancellationToken ct = default);
    Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default);

    /// <summary>Narrow Notifications-only leg (owner ruling
    /// 2026-12-21): the plan/override VALUE of
    /// notifications.push_alerts on the tenant's current episode,
    /// read even when that episode is Expired, Suspended or past
    /// grace — the SubscriptionExpired/Suspended billing alert and
    /// account-safety alerts must still send when the plan value is
    /// ON, or the alert about the lapse could never arrive. Still
    /// fail-closed: no episode, a Cancelled episode (including an
    /// unswept CancelAtUtc already passed), an unset value, an OFF
    /// value, or a missing/inactive feature all answer false. When
    /// the newest episode overall is Cancelled (or its CancelAtUtc
    /// has passed) an older lapsed episode never shadows it. The
    /// real reader restricts this leg to notifications.push_alerts
    /// itself: any other key answers false here however configured.
    /// This leg grants NO operational entitlement — every other
    /// feature keeps reading HasFeatureAsync, whose episode/status
    /// rules are unchanged. Only the Notifications module may call
    /// this (architecture source-scan pin).
    /// Default falls back to HasFeatureAsync for fakes; the real
    /// reader overrides it.</summary>
    Task<bool> HasFeatureForNotificationsAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => HasFeatureAsync(tenantId, featureKey, ct);
    Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default);
    Task<bool> IsWithinLimitAsync(Guid tenantId, string featureKey, decimal currentUsage, CancellationToken ct = default);
    Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>
/// The write-side counterpart of <see cref="ISubscriptionEntitlementReader"/> (D-101):
/// Subscription raises this signal when a mutation that can change an effective
/// entitlement has COMMITTED, so a consumer that caches entitlement answers (the
/// Store entitlement gate) can stop serving the pre-change answer immediately
/// instead of whenever its cache TTL happens to expire. The port lives in
/// Subscription.Contracts, mirroring <see cref="ISubscriptionAlertSender"/>:
/// Subscription knows THAT something changed, never who caches what.
///
/// Implementations must be non-throwing: the signal is raised after the billing
/// mutation has already committed, so a notification failure must never surface
/// as a failure of that mutation — the consumer's cache TTL remains the backstop
/// and freshness degrades to the pre-D-101 behaviour, never to a billing error.
/// Callers invoke it only after the mutation's save/transaction has committed
/// (post-commit ordering): a signal raised for a change that then rolled back
/// would let a concurrent reader re-resolve against the old state and cache
/// that stale answer under the new generation.
/// </summary>
public interface IEntitlementChangeNotifier
{
    /// <summary>One tenant's effective entitlement may have changed: assignment,
    /// plan request, overrides, status change (suspend/reactivate), cancellation,
    /// trial or grace extension, payment settlement, or a lifecycle transition.</summary>
    void NotifyTenantEntitlementChanged(Guid tenantId);

    /// <summary>The feature catalogue itself changed (a feature was created or its
    /// active flag flipped): the feature's scope is platform-wide, so every
    /// tenant's answer for that key may have changed.</summary>
    void NotifyFeatureEntitlementChanged(string featureKey);
}

/// <summary>Audit F-04: permanent tenant deletion purge. Trusted system
/// callers only (Integration TenantDeleted handler); idempotent. Audit
/// logs are retained (forensic basis, no customer PII); everything else
/// tenant-owned in this module is deleted, releasing slug/host names.</summary>
public interface ITenantDataPurge
{
    Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default);
}
