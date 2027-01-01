using System.Text.Json;
using System.Text.Json.Serialization;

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
    int GracePeriodDays, IReadOnlyList<EntitlementInput> Entitlements,
    // BILL-03 (D-174): the plan version's commission rate percent
    // (0-100, at most 4dp; null = plan sets no rate, inherit platform;
    // 0 = explicit free-commission plan). Writing a value that differs
    // from the stored draft value additionally requires
    // platform.commission.manage (draft-base SoD, BILL-02 §3.4).
    decimal? CommissionRatePercent = null);

/// <summary>Presence-aware optional decimal for request fields where
/// "absent" and "explicit null" mean different things. The one current
/// user is the plan draft commission rate (BILL-03 fix cycle): an
/// absent field keeps the stored draft rate, so a client that does not
/// know the field yet (the existing FE plan wizard) neither clears a
/// rate a commission-key holder set nor trips the draft-base SoD gate
/// on an ordinary price save; an explicit null clears it and an
/// explicit value sets/changes it, both SoD-gated against the stored
/// draft value. <c>default</c> is absent; the implicit conversion from
/// <see cref="decimal"/>? marks present, so a C# caller passing a
/// value or null explicitly is stating intent, while omitting the
/// argument is absent. On the wire it is a plain JSON number or null:
/// the converter runs only when the property is present in the JSON,
/// so absence survives binding — a plain <see cref="decimal"/>? could
/// not tell the two apart.</summary>
[JsonConverter(typeof(OptionalDecimalJsonConverter))]
public readonly record struct OptionalDecimal
{
    private OptionalDecimal(bool isPresent, decimal? value)
    {
        IsPresent = isPresent;
        Value = value;
    }

    public bool IsPresent { get; }
    public decimal? Value { get; }

    public static OptionalDecimal Absent => default;
    public static OptionalDecimal Of(decimal? value) => new(true, value);

    public static implicit operator OptionalDecimal(decimal? value) => Of(value);
    public static implicit operator OptionalDecimal(decimal value) => Of(value);
}

/// <summary>Wire shape of <see cref="OptionalDecimal"/>: a JSON number
/// or null, both read as present; writing emits the value or null.
/// Absence is expressed by the property not appearing at all, which
/// System.Text.Json leaves as <c>default</c> (absent).</summary>
public sealed class OptionalDecimalJsonConverter : JsonConverter<OptionalDecimal>
{
    // Explicit null is a stated intent (clear), not a missing value —
    // the converter must see it instead of the binder substituting
    // default, which would read as absent.
    public override bool HandleNull => true;

    public override OptionalDecimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType switch
        {
            JsonTokenType.Null => OptionalDecimal.Of(null),
            JsonTokenType.Number => OptionalDecimal.Of(reader.GetDecimal()),
            _ => throw new JsonException("Expected a number or null."),
        };

    public override void Write(Utf8JsonWriter writer, OptionalDecimal value, JsonSerializerOptions options)
    {
        if (value.Value is { } number) writer.WriteNumberValue(number);
        else writer.WriteNullValue();
    }
}

public sealed record UpdateDraftPlanRequest(string Name, string? Description, PlanVisibility Visibility,
    int DisplayOrder, bool Recommended, decimal MonthlyPrice, decimal AnnualPrice, string Currency, int TrialDays,
    int GracePeriodDays, IReadOnlyList<EntitlementInput> Entitlements,
    // BILL-03: presence-aware (see OptionalDecimal). Absent keeps the
    // stored draft rate and needs only
    // platform.subscriptions.manage, like resubmitting the stored
    // value; explicit null clears and an explicit value sets/changes,
    // and either difference from the stored draft value additionally
    // requires platform.commission.manage.
    OptionalDecimal CommissionRatePercent = default);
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
/// <summary>J-07 publish completeness: publishing requires an explicit
/// value (on/off, a count, or unlimited) for every registry entitlement
/// key, so a buyer never hits a fail-closed refusal for a key the plan
/// simply never mentioned. There is no acknowledgement bypass: a
/// partial plan — private arrangements included — cannot publish until
/// every key carries an explicit value (explicit off/0 is complete),
/// and the refusal names every missing key.</summary>
public sealed record PublishPlanRequest(DateTime EffectiveAtUtc);
public sealed record PlanDto(Guid Id, string Code, string Name, string? Description, PlanVisibility Visibility,
    PlanStatus Status, int DisplayOrder, bool Recommended, Guid? PublishedVersionId, int? PublishedVersionNumber,
    decimal? MonthlyPrice, decimal? AnnualPrice, string? Currency, int? TrialDays, int? GracePeriodDays,
    IReadOnlyList<EntitlementInput> Entitlements, PlanVersionDto? DraftVersion = null,
    // Lane D: when the projected published version actually goes live, so
    // platform wording can distinguish "published, starts on X" from live.
    DateTime? PublishedVersionEffectiveAtUtc = null,
    // BILL-03 (D8): the projected version's commission rate percent —
    // the SAME version that supplies price. On the anonymous catalogue
    // that is the published-effective version, so a draft or scheduled
    // future rate never leaks anonymously. Null = plan sets no rate
    // (no commission line on public pricing).
    decimal? CommissionRatePercent = null);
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
/// application code (audited 2026-12-11, extended 2026-12-20,
/// 2026-12-21 and 2026-12-28 (D-175): every GetEntitlementAsync /
/// HasFeatureAsync call site resolves to one of these fourteen —
/// twelve through Store's StoreFeatureKeys constants (that class
/// stays a literal mirror because Store.Contracts references no
/// other project by architecture rule; a Store.Tests pin asserts
/// the two never drift) plus notifications.push_alerts, read by
/// the Notifications module, and kitchen.display, read by the
/// Integration kitchen-board gate — neither is Store's. Feature creation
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
    public const string KitchenDisplay = "kitchen.display";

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
        // Owner 2026-12-28 (D-175): the kitchen BOARD screen only.
        // Definition only — no plan values are invented in code and
        // nothing seeds true; Basic does NOT include it (owner
        // ruling), higher plans may. Mandatory=false is part of the
        // ruling: the feature row must never be made mandatory
        // (that would force the board on in every plan and forbid
        // override-off, destroying the packaging) — create/update
        // refuse mandatory=true for this key. Scope is the board
        // surface (kitchen queue + kitchen transitions to
        // Preparing/Ready) only: moving orders to Preparing/Ready
        // from Orders and printing kitchen tickets stay available
        // without it, so a shop without the board can still cook.
        // Cutover (values before enforcement): a pinned plan
        // version with NO explicit kitchen.display value is a
        // pre-key legacy shop and keeps the board until renewal or
        // an override gives an explicit value; explicit false
        // denies, explicit true allows. See
        // ISubscriptionEntitlementReader.GetKitchenBoardAccessAsync.
        new KnownEntitlementKeyDto(KitchenDisplay, EntitlementType.Boolean,
            "Shows the kitchen board screen — the kitchen queue screen where kitchen staff start preparing orders and mark them ready. Without it, orders can still be moved to Preparing and Ready from the Orders page, and kitchen ticket printing keeps working.",
            "Kitchen",
            "Kitchen board"),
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
/// <summary>J-07 pinned-version counts (H-01): how many CURRENT
/// subscriptions (Pending/Trialing/Active/PastDue/Suspended) are pinned
/// to each published version of a plan. Publishing a new version does
/// not move pinned shops — they move at renewal or by override — so the
/// platform admin needs this count before assuming an edit reached
/// anyone. Counts only; no tenant rows. IsCurrentEffective marks the
/// newest published, already-effective version (the one new agreements
/// and renewals resolve to).</summary>
public sealed record PlanPinnedVersionCountDto(Guid PlanId, Guid PlanVersionId, int VersionNumber,
    PlanStatus Status, DateTime? EffectiveAtUtc, bool IsCurrentEffective, int SubscriptionCount);
public sealed record PlanVersionDto(Guid Id, int VersionNumber, string Name, PlanStatus Status,
    decimal MonthlyPrice, decimal AnnualPrice, string Currency, int TrialDays, int GracePeriodDays,
    DateTime? EffectiveAtUtc, IReadOnlyList<EntitlementInput> Entitlements,
    // BILL-03: this version's commission rate percent (null = inherit).
    decimal? CommissionRatePercent = null);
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
/// <summary>The two pending plan-change kinds (plan-change policy
/// 2027-01-01, superseding the D-175 full-price/restricted upgrade).
/// Upgrade = only the prorated difference for the days left in the
/// current cycle is invoiced at request (rounded to the nearest
/// Rs. 10, renewal date preserved, full new price from renewal);
/// the current plan keeps working normally while pending and the
/// new entitlements switch only after the difference is verified
/// in full (or, when the amount due is 0, after a platform admin
/// accepts the request). Downgrade = scheduled at next renewal,
/// current entitlements until then, no refund/credit, snapshot
/// applies at the effective date, over-limit resources are never
/// auto-deleted (additions over the new limits are refused
/// instead). One pending change maximum; either kind can be
/// cancelled before it takes effect.</summary>
public static class PendingChangeKinds
{
    public const string Upgrade = "Upgrade";
    public const string Downgrade = "Downgrade";
}

public sealed record SubscriptionSummaryDto(Guid Id, Guid TenantId, Guid PlanId, Guid PlanVersionId, string PlanName,
    int PlanVersion, SubscriptionStatus Status, BillingCycle BillingCycle, decimal AgreedPrice, string Currency,
    DateTime StartsAtUtc, DateTime? CurrentPeriodEndsAtUtc, DateTime? TrialEndsAtUtc, DateTime? GraceEndsAtUtc,
    int GraceExtensionDays, DateTime? CancelAtUtc, IReadOnlyList<EntitlementInput> Entitlements,
    string? TenantName = null,
    Guid? PendingPlanVersionId = null, string? PendingPlanName = null,
    BillingCycle? PendingBillingCycle = null, DateTime? PendingChangeAtUtc = null,
    DateTime? PendingChangeRequestedAtUtc = null, string? PendingPlanChangeStatus = null,
    // "Upgrade" (prorated-difference invoice issued; current plan
    // keeps working, new plan on verified payment / admin accept
    // when nothing is due) or "Downgrade" (scheduled at renewal);
    // PendingChangeInvoiceId is the upgrade bill to pay (also named
    // for a zero-due upgrade awaiting admin acceptance).
    string? PendingChangeKind = null, Guid? PendingChangeInvoiceId = null,
    bool TrialAlreadyUsed = false,
    // Audit B-07 (additive): the entitlement reader's effective status at
    // read time, which can differ from the stored Status between period/
    // grace end and the next lifecycle sweep.
    SubscriptionStatus? EffectiveStatus = null,
    // Plan & Bills follow-ups (2026-12-16, additive): see the summary above.
    Guid? PendingPlanId = null, string? CancellationReason = null,
    // J-08 (H-18): plain-words warnings when a scheduled change or
    // override edit loses deals / advanced reports / phone alerts —
    // losses the downgrade block deliberately does not block (existing
    // deals keep working; only new creation/reporting/alerting stops),
    // so the owner hears about them at scheduling time, not after.
    // Populated on the scheduling response only; null elsewhere.
    IReadOnlyList<string>? PlanChangeWarnings = null,
    // FE reconciliation (additive): same facts as
    // PendingChangeKind under the names the Plan & bills surface
    // reads. PendingChangeDirection is "Upgrade"/"Downgrade"
    // (a pre-extension scheduled row reads "Downgrade" — that is
    // how it behaves), null when nothing is pending.
    // PendingChangePrice is the target version's catalogue price
    // for the (preserved) cycle — the full price from renewal.
    // OperationsRestricted/RestrictionReason are RETAINED for wire
    // compatibility and are always false/null since 2027-01-01: a
    // pending plan change never restricts the current plan.
    string? PendingChangeDirection = null, decimal? PendingChangePrice = null,
    bool OperationsRestricted = false, string? RestrictionReason = null,
    // Plan-change policy 2027-01-01 (additive): the plain
    // calculation behind a pending change, so the surface shows
    // the maths without re-deriving it. CurrentPrice is what the
    // shop pays now for the cycle, NewPrice the target's full
    // cycle price (== PendingChangePrice), DaysLeft/DaysInPeriod
    // the prorated fraction at request time, AmountDue the
    // upgrade bill total (0 for a downgrade and for a zero-due
    // upgrade), AmountPaid the verified part already settled on
    // that bill, AmountOutstanding what is still owed before the
    // new plan can start. AwaitingAdminAcceptance is true exactly
    // for a zero-due upgrade: no payment to verify, a platform
    // admin accepts it (POST .../plan-change/accept) and only
    // then does the new plan start. Impact names current usage
    // against the target's numeric limits (branches, employees
    // per branch, delivery areas per branch) on single-summary
    // reads; null on list projections and when nothing is pending.
    decimal? PendingChangeCurrentPrice = null,
    decimal? PendingChangeNewPrice = null,
    int? PendingChangeDaysLeft = null,
    int? PendingChangeDaysInPeriod = null,
    decimal? PendingChangeAmountDue = null,
    decimal? PendingChangeAmountPaid = null,
    decimal? PendingChangeAmountOutstanding = null,
    bool PendingChangeAwaitingAdminAcceptance = false,
    IReadOnlyList<PlanChangeImpactDto>? PendingChangeImpact = null);

/// <summary>One numeric limit's effect in a pending plan change:
/// what the shop uses now against what the target plan allows.
/// CurrentUsage is null when usage could not be checked (never a
/// guessed zero); NewLimit is null when the target sets no value
/// or is Unlimited (Unlimited distinguishes the two). OverLimit is
/// true only when usage is known and above a finite limit —
/// excess resources are never deleted; additions over the new
/// limit are refused once the change takes effect.</summary>
public sealed record PlanChangeImpactDto(string FeatureKey, string Label,
    decimal? CurrentUsage, decimal? NewLimit, bool Unlimited, bool OverLimit);
// MVP-18 recorded default: trial is OPT-IN (D-146F no auto-trial);
// an untouched choice never starts a trial.
/// <summary>MVP-19: platform attention counts (pending/ageing payments,
/// overdue dues, trial/grace ending in 7 days, active renewals due in
/// 7 days, suspended). platform.subscriptions.manage only (BILL-11
/// P1-1 least-privilege shaping: a commission-only operator must not
/// read subscription aggregates; the commission queue counts have
/// their own either-key read, CommissionQueueCountsDto). The three
/// commission-derived counts below carry true values for every
/// subscriptions-guarded caller (BILL-11 P2-1: either-key
/// commission reads sanction them; zeroing was a false zero).
/// Counts only, no tenant rows.</summary>
public sealed record PlatformAttentionDto(int PendingPayments, int AgeingPendingPayments,
    int OverdueDues, int TrialOrGraceEndingSoon, int ActiveRenewalsDueSoon, int Suspended,
    // BILL-04 (D-174): commission queue visibility so exceptions and
    // pending final statements cannot sit unseen. Additive trailing
    // fields; older payloads read as zero.
    int OpenCommissionExceptions = 0, int PendingCommissionFinalStatements = 0,
    // BILL-07 (BILL-02 §8.2/§8.4): OverdueDues counts subscription-
    // purpose dues only; overdue commission dues are their own count,
    // never one unexplained combined number. Visibility/ageing only —
    // overdue commission never suspends or moves subscription state.
    int OverdueCommissionDues = 0,
    // BILL-11 reconciliation health (§15, additive): the same
    // health fields as CommissionQueueCountsDto, from the last
    // worker scan snapshot. ReconciliationScannedAtUtc null =
    // no scan has run in this process yet (counts are then
    // unknown, not proven zero; MissingOrdersUnknown reads
    // true, truncated false, deferred zero in that state);
    // otherwise the snapshot is at most ~24h old in steady
    // state (success-stamped 24h cadence, 1h failure retry —
    // older only while scans keep failing, which the stamp
    // shows). OpenExceptionsOver24h is clamped to the live
    // OpenCommissionExceptions count at read, so the snapshot
    // leg can never exceed the live leg. Counts/ages only, no
    // tenant rows.
    int OpenExceptionsOver24h = 0,
    double? OldestOpenExceptionAgeHours = null,
    int WaitingRefunds = 0,
    double? OldestWaitingRefundAgeHours = null,
    int ReconciliationIssues = 0,
    int SweepFailures = 0,
    int StatementGenerationStale = 0,
    double? OldestUnstatementedAccrualAgeHours = null,
    DateTime? ReconciliationScannedAtUtc = null,
    // Partial-scan visibility (additive): the missing-orders
    // leg's paging is bounded per tenant, so truncation and
    // unknown are first-class states, never silent lower
    // bounds. MissingOrdersDeferred = in-interval completions
    // neither accrued nor excepted but not yet missing
    // (flag-off catch-up, sweep not yet past them, recheck
    // grace); aged deferred (>35d) also count inside
    // ReconciliationIssues.
    bool ReconciliationScanTruncated = false,
    bool MissingOrdersUnknown = true,
    int MissingOrdersDeferred = 0,
    // Plan/billing Phase 4: the pending-review queue split by the
    // paid invoice's purpose (BILL-07 §8.4 — plan money and
    // commission money are never one unexplained combined number).
    // PendingPayments/AgeingPendingPayments above remain the totals
    // (the badge contract); these legs sum to them. Subscription
    // purposes count plan-side; every other purpose (Commission and
    // any unknown, fail-closed) counts commission-side, the same
    // complement the overdue-dues split uses. Additive trailing
    // fields; older payloads read as zero.
    int PendingPlanPayments = 0,
    int PendingCommissionPayments = 0,
    int AgeingPendingPlanPayments = 0,
    int AgeingPendingCommissionPayments = 0);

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
    IReadOnlyList<CurrencyTotalDto> OutstandingByCurrency,
    // BILL-07 (BILL-02 §8.4): the three aggregates above are
    // subscription-purpose only; commission money is split out here
    // so combined outstanding is never one unexplained number.
    // Null on older payloads.
    IReadOnlyList<CurrencyTotalDto>? CommissionInvoicedByCurrency = null,
    IReadOnlyList<CurrencyTotalDto>? CommissionOutstandingByCurrency = null,
    // BILL-08: CollectedByCurrency is subscription-purpose only
    // (approved payments verified in the window whose invoice is
    // a plan bill); commission collections ride this split, so
    // the three plan aggregates and the three commission
    // aggregates each foot on their own. Non-subscription
    // purposes count commission-side (fail-closed complement,
    // P1-3). Null on older payloads.
    IReadOnlyList<CurrencyTotalDto>? CommissionCollectedByCurrency = null,
    // BILL-09 P1.5 (additive): the commission queue counts, same
    // definitions and field names as PlatformAttentionDto —
    // open exceptions (shadow included, platform queue either
    // way, §5.1) and pending final statements by derivation
    // (closed Live intervals with unstatemented owner rows or
    // an unforced exception-blocked final, §2.2; never stored
    // FinalStatementState). Zero on older payloads. BILL-11
    // P1-1/P2-1: overview/attention are
    // platform.subscriptions.manage only, and these counts carry
    // true values for every caller who passes that guard; a
    // commission-only operator reads the same counts from the
    // either-key CommissionQueueCountsDto read instead.
    int OpenCommissionExceptions = 0,
    int PendingCommissionFinalStatements = 0);

/// <summary>BILL-11 P1-1: the commission queue counts as their own
/// platform commission read (GET
/// /platform/subscriptions/commission/queue-counts), readable with
/// EITHER platform money key (platform.subscriptions.manage OR
/// platform.commission.manage, BILL-02 §10.2 either-key commission
/// reads) — the least-privilege replacement for reading them off
/// the subscriptions-only overview/attention aggregates.
/// OpenExceptions = open commission exceptions, shadow included
/// (§5.1); PendingFinalStatements = pending final statements by
/// set-based derivation (§2.2; never stored FinalStatementState).
/// Identical predicates to the overview/attention count fields, so
/// every caller reads the same values on every surface they can
/// reach. BILL-11 (§15) additive health fields follow the two
/// original fields unchanged: open-exception ageing, waiting
/// refund drives, reconciliation issue total (missing/coexistence/
/// footing/negative-credit/rate-overlap categories from the last
/// worker scan; a lower bound if the order-facts port is
/// unregistered), sweep stream failures, stale statement
/// generation tenants, oldest unstatemented Live accrual age.
/// Health values come from the last scan snapshot —
/// ReconciliationScannedAtUtc null means no scan has run in this
/// process yet (unknown, not proven zero; in that state
/// MissingOrdersUnknown=true, ReconciliationScanTruncated=false,
/// MissingOrdersDeferred=0 — gate on the null stamp first);
/// otherwise the snapshot is at most ~24h old in steady state
/// (success-stamped 24h cadence, failed scans retry after 1h,
/// so older only while scans keep failing). OpenExceptionsOver24h
/// is clamped to the live OpenExceptions count at read and
/// OldestOpenExceptionAgeHours reads null when no exception is
/// currently open, so snapshot legs never contradict the live
/// count. ReconciliationScanTruncated=true means the bounded
/// per-tenant paging did not examine the whole missing-orders
/// window (counts are lower bounds); MissingOrdersUnknown=true
/// means the missing leg could not be determined (no scan yet,
/// order-facts port unregistered, or tenants left unscanned by
/// the paging budget); MissingOrdersDeferred counts
/// in-interval completions neither accrued nor excepted but not
/// yet missing (flag-off catch-up, sweep not yet past them,
/// 24h recheck grace), with aged deferred (&gt;35d) also counted
/// inside ReconciliationIssues. Counts/ages only, no tenant
/// names or PII.</summary>
public sealed record CommissionQueueCountsDto(
    int OpenExceptions, int PendingFinalStatements,
    int OpenExceptionsOver24h = 0,
    double? OldestOpenExceptionAgeHours = null,
    int WaitingRefunds = 0,
    double? OldestWaitingRefundAgeHours = null,
    int ReconciliationIssues = 0,
    int SweepFailures = 0,
    int StatementGenerationStale = 0,
    double? OldestUnstatementedAccrualAgeHours = null,
    DateTime? ReconciliationScannedAtUtc = null,
    bool ReconciliationScanTruncated = false,
    bool MissingOrdersUnknown = true,
    int MissingOrdersDeferred = 0);

public sealed record TenantPlanRequest(Guid PlanVersionId, BillingCycle BillingCycle, bool StartTrial = false);
public sealed record AssignSubscriptionRequest(Guid TenantId, Guid PlanVersionId, BillingCycle BillingCycle,
    DateTime? StartsAtUtc = null, int? TrialDays = null, decimal? AgreedPrice = null, string? Reason = null,
    IReadOnlyList<EntitlementInput>? Overrides = null,
    // J-09 explicit agreement terms: supplying an AgreedPrice (even one
    // equal to the catalogue price) or any of these fields records a
    // SubscriptionAgreement row, so renewal behaviour is explicit
    // instead of inferred from price inequality.
    string? AgreementTerms = null, DateTime? AgreementValidUntilUtc = null,
    AgreementRenewalBehaviour? AgreementRenewalBehaviour = null);
public sealed record CustomSubscriptionAgreementRequest(Guid PlanVersionId, BillingCycle BillingCycle,
    DateTime? StartsAtUtc = null, int? TrialDays = null, decimal? AgreedPrice = null, string? Reason = null,
    IReadOnlyList<EntitlementInput>? Overrides = null,
    string? AgreementTerms = null, DateTime? AgreementValidUntilUtc = null,
    AgreementRenewalBehaviour? AgreementRenewalBehaviour = null);

/// <summary>J-09 (I-6/H-03): what happens to a negotiated price at
/// renewal. KeepAgreedPrice: the agreed price survives renewal re-
/// snapshot while the agreement is active and in validity — including
/// when it equals the catalogue price today. FollowCatalogue: the
/// agreement is recorded for audit/terms, but renewal reprices from
/// the plan's current catalogue terms like any standard subscription.</summary>
public enum AgreementRenewalBehaviour { KeepAgreedPrice, FollowCatalogue }
public enum AgreementStatus { Active, Ended, Superseded }
/// <summary>One explicit private agreement record. Terms is the plain
/// wording agreed; validity bounds when KeepAgreedPrice applies
/// (ValidUntilUtc null = until ended/superseded); history is retained
/// (Ended/Superseded rows are never deleted) and every transition is
/// audited with before/after facts.</summary>
public sealed record SubscriptionAgreementDto(Guid Id, Guid TenantId, Guid SubscriptionId,
    Guid PlanId, Guid PlanVersionId, decimal AgreedPrice, string Currency, BillingCycle BillingCycle,
    string Terms, DateTime ValidFromUtc, DateTime? ValidUntilUtc,
    AgreementRenewalBehaviour RenewalBehaviour, AgreementStatus Status,
    Guid? CreatedBy, DateTime CreatedAtUtc, DateTime? EndedAtUtc, string? EndReason);
/// <summary>Record (or replace) the explicit agreement for a tenant's
/// current subscription. AgreedPrice null keeps the subscription's
/// current price; a different price applies from the next invoice
/// (already-issued invoices are untouched) and is audited before/after.
/// Reason is required: this is a commercial-terms act.</summary>
public sealed record RecordAgreementRequest(decimal? AgreedPrice, string Terms, string Reason,
    DateTime? ValidFromUtc = null, DateTime? ValidUntilUtc = null,
    AgreementRenewalBehaviour RenewalBehaviour = AgreementRenewalBehaviour.KeepAgreedPrice);
public sealed record EndAgreementRequest(string Reason);
public sealed record ChangePlanRequest(Guid PlanVersionId, BillingCycle BillingCycle, bool AtNextRenewal = true, string? Reason = null);
/// <summary>Platform admin accepting a pending upgrade whose
/// prorated amount due is 0 (or already fully verified): there is
/// no payment to verify, so acceptance is the act that starts the
/// new plan. Reason is an optional operator note, audited.</summary>
public sealed record AcceptPlanChangeRequest(string? Reason = null);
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
    string? ProofUrl = null,
    // Pay Bill (owner 2026-12-30): who sent the money — REQUIRED on
    // every tenant submission (validator-enforced; optional in the
    // record shape only so older constructions bind and then fail
    // validation plainly instead of not compiling/binding).
    // SenderMobile is stored normalized to E.164 (+92…) via the
    // shared PhoneNumbers rule; SenderName is the account/wallet
    // holder name as the tenant typed it (trimmed, max 160).
    string? SenderName = null, string? SenderMobile = null);
public sealed record VerifyManualPaymentRequest(string? Reason = null);
/// <summary>Platform operator recording cash received in person against a tenant's open
/// invoice (D-029). The method is fixed to Cash by the endpoint; Note is the operator's
/// optional note, kept on the payment as its remarks.</summary>
public sealed record RecordCashPaymentRequest(Guid InvoiceId, decimal Amount, string? Note = null,
    // Plan/billing Phase 4: optional caller idempotency key. When the
    // operator client supplies one, a retried recording (double-tap,
    // network retry) replays the recorded payment instead of
    // recording the same cash twice — including partial/over
    // recordings, which are otherwise legitimately repeatable and so
    // cannot be deduplicated by amount alone. Same key with
    // different invoice/amount/note is an idempotency_conflict.
    // Absent key keeps the historical behaviour exactly (exact-full
    // recordings replay by their deterministic per-invoice key;
    // partial/over recordings without a key record each time).
    string? IdempotencyKey = null);
/// <summary>Platform owner extending one tenant's subscription grace period (D-041) —
/// per-store under the one-tenant-one-store model. AdditionalDays (1–90) accumulates on
/// the subscription and, when the subscription is already in grace, shifts its grace end
/// by the same amount; granted to an expired subscription it revives the subscription
/// into grace for the granted days. Reason is required and is recorded on the audit
/// entry.</summary>
public sealed record ExtendGracePeriodRequest(int AdditionalDays, string Reason);
/// <summary>Invoice purposes (BILL-02 §8.2, BILL-07): the one
/// vocabulary every settlement path branches on. Only the three
/// subscription purposes may mutate subscription status/period/
/// trial/grace/agreed price/plan version when settled; a Commission
/// invoice settles invoice/payment/credit only and stays settleable
/// in every subscription state. Unknown purposes fail closed as
/// non-subscription (no activation side effects).</summary>
public static class InvoicePurposes
{
    public const string Initial = "Initial";
    public const string Renewal = "Renewal";
    public const string PlanChange = "PlanChange";
    public const string Commission = "Commission";

    public static bool IsSubscriptionPurpose(string? purpose)
        => purpose is Initial or Renewal or PlanChange;
    public static bool IsCommission(string? purpose) => purpose == Commission;

    /// <summary>The subscription-purpose set for EF predicates
    /// (BILL-08 P1-3): subscription legs test membership in this
    /// set, never <c>Purpose != Commission</c> — an unknown purpose
    /// (legacy/corrupt row, future kind) must fail closed as
    /// non-subscription everywhere: never voided by a subscription
    /// ending, never the renewal/grace/entitlement invoice, never
    /// counted as plan money, and treated like commission for
    /// separation-of-duties and void refusal. A database check
    /// constraint (CK_SUB_Invoices_Purpose) pins the vocabulary;
    /// this set is the code-side wall if a row ever predates it.</summary>
    public static readonly string[] SubscriptionPurposes =
        { Initial, Renewal, PlanChange };
}

public sealed record InvoiceLineDto(string Description, decimal Quantity, decimal UnitPrice, decimal Amount,
    // BILL-07 additive (§9.5): Subscription | Commission line kind and
    // the statement a commission line aggregates; defaults keep older
    // constructions/payloads truthful for subscription lines.
    string LineKind = "Subscription", Guid? CommissionStatementId = null);
public sealed record InvoiceDto(Guid Id, string Number, Guid SubscriptionId, DateTime IssuedAtUtc, DateTime DueAtUtc,
    DateTime PeriodStartUtc, DateTime PeriodEndUtc, string Currency, decimal Subtotal, decimal Total, decimal Paid,
    decimal Outstanding, InvoiceStatus Status, IReadOnlyList<InvoiceLineDto> Lines,
    // BILL-07 additive (§9.5): Initial | Renewal | PlanChange |
    // Commission (InvoicePurposes). Null only on older payloads; the
    // service always populates it.
    string? Purpose = null);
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
    string? NextStep = null,
    // BILL-07 additive (§9.5): the invoice's purpose
    // (InvoicePurposes), populated wherever the invoice is known so
    // operators/clients can label a commission bill as such.
    string? Purpose = null,
    // Pay Bill (owner 2026-12-30), appended: who sent the money
    // (null on legacy rows and operator-recorded cash, which has no
    // sender), and the review audit facts. VerifiedById travels so
    // the Integration layer can compose VerifiedByName from Identity
    // facts Subscription never reads; tenant-facing lists leave both
    // null (the tenant sees VerifiedAtUtc only).
    string? SenderName = null, string? SenderMobile = null,
    DateTime? VerifiedAtUtc = null, Guid? VerifiedById = null,
    string? VerifiedByName = null, string? VerificationReason = null)
{
    /// <summary>Stable merchant-facing submission reference
    /// (PAY-XXXXXXXXXXXX), derived deterministically from the
    /// payment id — the same value on the submitted confirmation,
    /// the tenant history and the admin queue, with no second
    /// numbering system to keep in step. It names the SUBMISSION;
    /// Reference above remains the tenant's own transaction id.</summary>
    public string SubmissionReference =>
        "PAY-" + Id.ToString("N")[..12].ToUpperInvariant();
}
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

/// <summary>D-175: one included feature/limit of a default-plan
/// option, in plain words for the platform card. Value is already
/// formatted ("On" / "Off" / "5" / "Unlimited") — clients never
/// humanize keys or values themselves.</summary>
public sealed record DefaultPlanFeatureDto(string Key, string Name, string Value);

/// <summary>D-175: the platform's current default plan (the plan
/// every NEW shop is auto-assigned at business creation), resolved
/// to its current published version for display. Version/price
/// facts are null when the plan currently has no published,
/// already-effective version; Eligible + EligibilityIssues say
/// plainly whether new shops can be assigned it right now (a
/// default that rotted after being set — paused, incomplete —
/// stays visible here instead of silently assigning nothing).
/// BillingCycle is always Monthly (the enum, serialized like
/// every other subscription DTO): auto-assignment's cycle is
/// server-fixed, never a browser or config choice. IsPrivate
/// defaults are allowed and must never leak into the merchant
/// catalogue or plan-change pickers. ChangedByName is composed by
/// the Integration endpoint from Identity facts (Subscription
/// never resolves user names); ChangedById rides along for that
/// composition. ConcurrencyToken is the optimistic-concurrency
/// stamp the next PUT must echo.</summary>
public sealed record DefaultPlanCurrentDto(Guid PlanId, string PlanName,
    Guid? VersionId, int? VersionNumber, decimal? Price, string? Currency,
    BillingCycle BillingCycle, bool IsPrivate, bool Eligible,
    IReadOnlyList<string> EligibilityIssues, string? ChangedByName,
    DateTime ChangedAtUtc, string? Reason, string ConcurrencyToken,
    decimal? CommissionRatePercent, Guid? ChangedById = null,
    // D-175 owner extension: the default is a specific VERSION.
    // IsCurrentVersion is false when a newer published version of
    // the same plan exists — new shops still get the configured
    // version until the admin re-points; Latest* names the newer
    // version so the card can flag it.
    bool IsCurrentVersion = true, Guid? LatestVersionId = null,
    int? LatestVersionNumber = null,
    // FE reconciliation aliases of the three fields above:
    // IsCurrentPublishedVersion == IsCurrentVersion;
    // CurrentPublishedVersion* == Latest* (the plan's newest
    // published effective version, which equals the configured
    // version when IsCurrentPublishedVersion is true).
    bool IsCurrentPublishedVersion = true,
    Guid? CurrentPublishedVersionId = null,
    int? CurrentPublishedVersionNumber = null);

/// <summary>D-175: one plan the platform may pick as the default
/// right now — published, current version complete with an
/// explicit value for every registry key, mandatory features
/// satisfied. Private plans are included (platform surface only).
/// Price is the monthly catalogue price a new shop would be
/// billed; CommissionRatePercent is the resolved version's plan
/// commission leg (null = inherit platform) so the card shows
/// what every new shop would carry when commission enables.</summary>
public sealed record DefaultPlanOptionDto(Guid PlanId, string PlanName,
    Guid VersionId, int VersionNumber, decimal Price, string Currency,
    BillingCycle BillingCycle, bool IsPrivate, decimal? CommissionRatePercent,
    IReadOnlyList<DefaultPlanFeatureDto> Features,
    // True when this is the plan's newest published effective
    // version; older eligible versions are listed too because the
    // default may deliberately pin one.
    bool IsCurrentVersion = true,
    bool IsCurrentPublishedVersion = true);

/// <summary>D-175: one structured default-plan change (old/new
/// plan, actor, reason, time) — reconstructable without parsing
/// audit reason text. OldPlanName is null for the first setting.
/// ChangedByName is endpoint-composed like the current row's.</summary>
public sealed record DefaultPlanHistoryDto(string? OldPlanName, string NewPlanName,
    string? ChangedByName, string Reason, DateTime ChangedAtUtc,
    Guid? ChangedById = null, int? OldVersionNumber = null,
    int? NewVersionNumber = null);

/// <summary>D-175: one shop whose default assignment failed and
/// which still has no current subscription — the platform
/// attention surface for a missing/ineligible default, so the
/// failure is discovered by the platform, not by merchants.
/// TenantName is endpoint-composed from Tenant facts.</summary>
public sealed record DefaultAssignmentFailureDto(Guid TenantId, string? TenantName,
    string Reason, DateTime OccurredAtUtc);

/// <summary>D-175: default-plan attention facts: recent
/// unresolved assignment failures (newest first, one per shop)
/// and how many shops currently have no current subscription.</summary>
public sealed record DefaultPlanAttentionDto(
    IReadOnlyList<DefaultAssignmentFailureDto> AssignmentFailures,
    int PlanLessTenantCount);

/// <summary>D-175: GET/PUT /platform/subscription/default-plan
/// shape. Current is null when no default has ever been set —
/// new shops then get NO subscription (explicit setup-pending,
/// never a silent fallback plan).</summary>
public sealed record DefaultPlanSettingsDto(DefaultPlanCurrentDto? Current,
    IReadOnlyList<DefaultPlanOptionDto> EligiblePlans,
    IReadOnlyList<DefaultPlanHistoryDto> History,
    DefaultPlanAttentionDto Attention);

/// <summary>D-175: set the default plan VERSION (PlanId +
/// VersionId; the version must belong to the plan). Reason is
/// required (a pricing/entitlement decision for every future
/// shop). ConcurrencyToken echoes the token from the last GET
/// (null when no default is set yet); a stale token is a plain
/// 409, never a silent last-write-wins.</summary>
public sealed record SetDefaultPlanRequest(Guid PlanId, string? Reason,
    string? ConcurrencyToken = null, Guid VersionId = default);

/// <summary>D-175: the truthful outcome of one default-assignment
/// attempt (business creation, heal retry). AssignmentState is
/// "assigned" (this attempt created the subscription),
/// "existing" (a current subscription already existed and always
/// wins — never replaced or corrected to the default), or
/// "setup_pending" (no default configured, or the default is
/// ineligible: the shop shell exists, NO subscription or invoice
/// was created, operations stay fail-closed, and a later retry
/// heals once the platform fixes the default; ALSO the answer
/// when business creation re-runs for a shop whose episode has
/// ended — SubscriptionStatus then names the ended status and
/// nothing is assigned, because rejoin is the explicit retry
/// endpoint, never an onboarding side effect).
/// SubscriptionStarted is true exactly when a current
/// subscription exists after the attempt. Auto-assignment is not
/// payment: a paid default lands Pending with AmountDue owed and
/// the period clock already running from assignment; a free
/// default lands Active with AmountDue 0. Trial is forced to 0
/// even when the plan version carries trial days.</summary>
public sealed record DefaultAssignmentDto(string AssignmentState,
    bool SubscriptionStarted, string? PlanName, string? SubscriptionStatus,
    decimal? AmountDue, string? Currency, DateTime? PeriodEndsAtUtc,
    string Message);

/// <summary>D-175 kitchen-board verdict for staff surfaces,
/// readable without subscription.view and carrying no billing
/// facts. State is "included" (entitled + explicit true),
/// "not_included" (entitled + explicit false / mis-typed /
/// inactive feature), "legacy_included" (entitled + no explicit
/// value on the pinned version — a pre-key shop grandfathered
/// until renewal/override states a value), or "paused" (no
/// entitled subscription: none, Pending, Suspended, Expired or
/// Cancelled — the board refuses, but the plan may include it
/// once the shop is entitled again).</summary>
public sealed record KitchenBoardAccessDto(string State);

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
    /// <summary>J-07: pinned-version subscription counts for one plan
    /// (platform-guarded in the service). Default body keeps fakes
    /// compiling; SubscriptionService implements the grouped count.</summary>
    Task<SubscriptionResult<IReadOnlyList<PlanPinnedVersionCountDto>>> ListPlanPinnedCountsAsync(
        Guid planId, CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<IReadOnlyList<PlanPinnedVersionCountDto>>.Fail(
            "subscription.not_found", "Plan was not found.", 404));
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
    /// <summary>J-09 Commercial Terms: record/replace/end/read the
    /// explicit agreement for one tenant. Platform-guarded; tenant
    /// reads its own via ITenantSubscriptionService. Default bodies
    /// keep fakes compiling.</summary>
    Task<SubscriptionResult<SubscriptionAgreementDto>> RecordAgreementAsync(Guid tenantId,
        RecordAgreementRequest request, CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<SubscriptionAgreementDto>.Fail(
            "subscription.not_found", "No current subscription was found.", 404));
    Task<SubscriptionResult<SubscriptionAgreementDto>> EndAgreementAsync(Guid tenantId,
        EndAgreementRequest request, CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<SubscriptionAgreementDto>.Fail(
            "subscription.agreement_not_found", "No active agreement was found.", 404));
    Task<SubscriptionResult<SubscriptionAgreementDto?>> GetAgreementAsync(Guid tenantId,
        CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<SubscriptionAgreementDto?>.Success(null));
    Task<SubscriptionResult<IReadOnlyList<SubscriptionAgreementDto>>> ListAgreementHistoryAsync(
        Guid tenantId, CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<IReadOnlyList<SubscriptionAgreementDto>>.Success(
            Array.Empty<SubscriptionAgreementDto>()));
    Task<SubscriptionResult<SubscriptionSummaryDto>> SetOverridesAsync(Guid tenantId, IReadOnlyList<EntitlementInput> overrides,
        ChangeSubscriptionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionSummaryDto>> SuspendAsync(Guid tenantId, ChangeSubscriptionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionSummaryDto>> ReactivateAsync(Guid tenantId, ChangeSubscriptionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionSummaryDto>> ExtendTrialAsync(Guid tenantId, int additionalDays, ChangeSubscriptionRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionSummaryDto>> ExtendGracePeriodAsync(Guid tenantId, ExtendGracePeriodRequest request, CancellationToken ct = default);
    Task<SubscriptionPage<InvoiceDto>> ListInvoicesAsync(Guid tenantId, int page, int pageSize, CancellationToken ct = default);
    Task<SubscriptionResult<ManualPaymentDto>> VerifyPaymentAsync(Guid paymentId, bool approve, VerifyManualPaymentRequest request, CancellationToken ct = default);
    /// <summary>Accepts one tenant's pending upgrade when nothing
    /// is outstanding on its prorated bill (amount due 0, or fully
    /// verified but not yet applied): the new plan version pins
    /// immediately, renewal date preserved. Refuses while any
    /// amount is still owed — acceptance never substitutes for
    /// verified payment — and refuses downgrades (they apply at
    /// renewal by themselves). platform.subscriptions.manage only.
    /// Default body keeps test fakes compiling.</summary>
    Task<SubscriptionResult<SubscriptionSummaryDto>> AcceptPendingPlanChangeAsync(
        Guid tenantId, AcceptPlanChangeRequest request, CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<SubscriptionSummaryDto>.Fail(
            "subscription.no_pending_change", "There is no pending plan change to accept.", 409));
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
    /// <summary>BILL-11 P1-1 commission queue counts: either
    /// platform money key, counts only. Default body keeps fakes
    /// compiling; SubscriptionService implements the real read.</summary>
    Task<SubscriptionResult<CommissionQueueCountsDto>> GetCommissionQueueCountsAsync(
        CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<CommissionQueueCountsDto>.Fail(
            "subscription.not_found", "Commission queue counts are not available.", 404));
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
    /// <summary>D-175: the default-plan card read (current default,
    /// eligible plans, structured history, assignment attention).
    /// platform.subscriptions.manage, read fresh — never cached.
    /// Default body keeps fakes compiling.</summary>
    Task<SubscriptionResult<DefaultPlanSettingsDto>> GetDefaultPlanAsync(CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<DefaultPlanSettingsDto>.Fail(
            "subscription.not_found", "Default plan settings are not available.", 404));
    /// <summary>D-175: set/change the default plan for NEW shops
    /// only — existing shops are never touched. Eligible plans
    /// only, reason required, optimistic concurrency (stale token
    /// = plain 409). Returns the fresh GET shape.</summary>
    Task<SubscriptionResult<DefaultPlanSettingsDto>> SetDefaultPlanAsync(
        SetDefaultPlanRequest request, CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<DefaultPlanSettingsDto>.Fail(
            "subscription.not_found", "Default plan settings are not available.", 404));
}

/// <summary>
/// Tenant-facing subscription operations (D-032). Tenant identity is derived from trusted
/// context, never from the request: every method acts on the caller's own subscription,
/// invoices and payments.
/// </summary>
public interface ITenantSubscriptionService
{
    Task<SubscriptionResult<SubscriptionSummaryDto>> GetCurrentAsync(CancellationToken ct = default);
    /// <summary>J-09: the caller's own active agreement, or null. Own
    /// tenant only — the route carries no tenant id.</summary>
    Task<SubscriptionResult<SubscriptionAgreementDto?>> GetMyAgreementAsync(CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<SubscriptionAgreementDto?>.Success(null));
    Task<SubscriptionResult<SubscriptionSummaryDto>> RequestPlanAsync(TenantPlanRequest request, CancellationToken ct = default);
    Task<SubscriptionResult<SubscriptionSummaryDto>> RequestChangeAsync(ChangePlanRequest request, CancellationToken ct = default);
    /// <summary>Cancels the caller's pending plan change any time
    /// before it takes effect (upgrade: before verified payment /
    /// admin acceptance; downgrade: before renewal): clears every
    /// pending-change marker, leaving status, period, price and
    /// entitlements untouched. The change's bill is voided; any
    /// verified part-payment on it becomes account credit for the
    /// next bill, and a payment still awaiting review is expired
    /// (its reference released). No current subscription is
    /// subscription.not_found (404); no pending change is
    /// subscription.no_pending_change (409). Audited as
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
    /// <summary>D-175 heal/rejoin: idempotently assign the
    /// platform default plan to the caller's own shop when it has
    /// no current subscription (covers a missing-default signup
    /// after the platform fixes the default, and rejoin after
    /// cancel/expire — rejoin is default re-assignment, never
    /// merchant self-selection). An existing current subscription
    /// always wins. subscription.manage, fresh-checked.
    /// Default body keeps fakes compiling.</summary>
    Task<SubscriptionResult<DefaultAssignmentDto>> RetryDefaultAssignmentAsync(CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<DefaultAssignmentDto>.Fail(
            "subscription.not_found", "Default assignment is not available.", 404));
    /// <summary>D-175: kitchen-board verdict for any authenticated
    /// tenant member — deliberately NO subscription.view, so
    /// kitchen staff without billing visibility still get a
    /// truthful included/not-included/paused answer. No billing
    /// facts. Default body keeps fakes compiling.</summary>
    Task<SubscriptionResult<KitchenBoardAccessDto>> GetKitchenBoardAccessAsync(CancellationToken ct = default)
        => Task.FromResult(SubscriptionResult<KitchenBoardAccessDto>.Success(
            new KitchenBoardAccessDto("paused")));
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
    /// <summary>Platform scope (BILL-03, D-174): set/clear/schedule
    /// commission rates and change a plan draft's commission rate.
    /// Separate from PlatformManage so a settlement/support operator
    /// can hold one without the other (SoD, BILL-02 §10).</summary>
    public const string PlatformCommissionManage = "platform.commission.manage";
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
    SubscriptionSuspended,
    // BILL-04 (D-174): first open commission exception for a Live
    // tenant. Tenant copy (BILL-10 renders by kind): "Some orders
    // are waiting for a commission rate. Dastarkhwan has been told.
    // You do not need to do anything." Shadow exceptions alert
    // nobody tenant-side.
    CommissionExceptionWaiting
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

/// <summary>
/// Plan/billing Phase 4: tells the platform plane that a tenant
/// payment is waiting for review, so the operator queue does not
/// depend on someone happening to look at it. The port lives in
/// Subscription.Contracts (the ISubscriptionAlertSender shape):
/// Subscription knows THAT a payment was submitted; the composition
/// (Integration bridge) raises the existing Notifications
/// ManualPaymentSubmitted ledger kind — no new messaging service,
/// no second send path. Delivery stays behind the born-dark
/// notifications.push_delivery flag and provider custody: raising
/// records the event, it never claims a phone was reached.
/// Implementations must be non-throwing and idempotent per payment
/// id (a replayed submission raises the same dedupe key); the
/// payment is already committed when this is called, so a
/// notification failure must never fail the submission.
/// </summary>
public interface IPlatformPaymentSubmittedNotifier
{
    Task NotifyPaymentSubmittedAsync(Guid tenantId, Guid paymentId,
        CancellationToken ct = default);
}

/// <summary>
/// Plan/billing Phase 4: proves a submitted payment-proof URL is a
/// real stored upload of purpose payment-proof in the caller's own
/// tenant scope — beyond the URL shape the validator checks (a
/// well-shaped URL can name a file that does not exist, or a public
/// logo/menu picture). Implemented by the Web host over its media
/// storage (file storage is host infrastructure; Subscription never
/// touches disk). When no implementation is registered (hand-built
/// instances, tests) the shape check stands alone; production
/// composition always registers one. A verifier that cannot answer
/// must answer false (fail closed), never guess.
/// </summary>
public interface IPaymentProofVerifier
{
    Task<bool> IsStoredPaymentProofAsync(Guid tenantId, string proofUrl,
        CancellationToken ct = default);

    /// <summary>Assign/delete race lock: proof submission holds this
    /// per-tenant lock from the stored-proof check through the
    /// payment save; the host delete path holds the same lock from
    /// its reference scan through removal. Default: no-op (test
    /// doubles).</summary>
    Task<IAsyncDisposable> AcquireMediaAssignmentLockAsync(Guid tenantId,
        CancellationToken ct = default)
        => Task.FromResult<IAsyncDisposable>(NoOpMediaLock.Instance);

    private sealed class NoOpMediaLock : IAsyncDisposable
    {
        public static readonly NoOpMediaLock Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// Plan/billing Phase 4: the media-delete guard's read — is this
/// proof URL attached to a payment still awaiting review? The host
/// media endpoint refuses to delete such a file (the operator must
/// be able to open the proof while verifying); proofs of decided
/// payments and never-submitted uploads stay deletable by their
/// tenant. Implemented by SubscriptionService over its own payment
/// rows; the answer names no payment facts.
/// </summary>
public interface IPaymentProofReferenceReader
{
    Task<bool> IsProofAwaitingReviewAsync(Guid tenantId, string proofUrl,
        CancellationToken ct = default);

    /// <summary>Media lifecycle: every proof reference with its plain
    /// where-used label, for the photo library and delete guard.
    /// Default empty for test doubles.</summary>
    Task<IReadOnlyList<ProofMediaReference>> ListProofMediaReferencesAsync(
        Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ProofMediaReference>>(Array.Empty<ProofMediaReference>());
}

/// <summary>One payment-proof media reference: exact URL + label.</summary>
public sealed record ProofMediaReference(string MediaUrl, string UsedWhere);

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
    /// <summary>D-175: the kitchen-board verdict with the
    /// values-before-enforcement cutover rule — entitled +
    /// explicit Boolean true = "included"; entitled + explicit
    /// false / mis-typed numeric / inactive feature =
    /// "not_included" (strict Boolean, fail closed); entitled +
    /// NO explicit value on the pinned version (and no override)
    /// = "legacy_included" (pre-key shop, grandfathered until
    /// renewal/override states a value, so existing boards never
    /// switch off on deploy); no entitled episode (none /
    /// Pending / Suspended / Expired / Cancelled) = "paused".
    /// An explicit override always wins over the plan value.
    /// Default body derives the same states from
    /// GetEntitlementAsync + GetStatusAsync for fakes; the real
    /// reader overrides it with the precise row-level read
    /// (inactive-feature and override shapes included).</summary>
    async Task<KitchenBoardAccessDto> GetKitchenBoardAccessAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        var entitlement = await GetEntitlementAsync(
            tenantId, KnownEntitlementKeys.KitchenDisplay, ct);
        if (entitlement.Configured)
            return new KitchenBoardAccessDto(
                entitlement.Type == EntitlementType.Boolean
                    && entitlement.BooleanValue == true
                    ? "included" : "not_included");
        var status = await GetStatusAsync(tenantId, ct);
        return new KitchenBoardAccessDto(
            status is SubscriptionStatus.Active or SubscriptionStatus.Trialing
                or SubscriptionStatus.PastDue
                ? "legacy_included" : "paused");
    }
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

/// <summary>D-175: trusted system entry for default-plan
/// auto-assignment at business creation. The ONLY production
/// caller is Integration's onboarding workflow (after the tenant
/// and its roles exist); endpoint handlers must never call this
/// — merchants reach assignment through business creation or the
/// permission-guarded heal retry, never by naming a tenant.
/// Idempotent by tenant: an existing current subscription always
/// wins; missing/ineligible default creates nothing and answers
/// setup_pending truthfully. This onboarding entry heals only a
/// never-subscribed / setup-pending shop — an ended
/// (cancelled/expired) episode is NOT rejoined here; rejoin is
/// the explicit retry endpoint. No plan/cycle/trial/price input
/// exists on this surface by design.</summary>
public interface IDefaultPlanAssignmentService
{
    Task<DefaultAssignmentDto> AssignDefaultPlanAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>Audit F-04: permanent tenant deletion purge. Trusted system
/// callers only (Integration TenantDeleted handler); idempotent. Audit
/// logs are retained (forensic basis, no customer PII); everything else
/// tenant-owned in this module is deleted, releasing slug/host names.</summary>
public interface ITenantDataPurge
{
    Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default);
}
