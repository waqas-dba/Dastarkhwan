using CoreKit.Catalog.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;

namespace Dastarkhwan.Integration.Onboarding;

/// <summary>How the readiness answer is shaped for this caller (OB-03):
/// tenant scope vs branch-partial (authorized branch ids; null = all),
/// and whether billing detail may be shown (subscription.view).</summary>
internal sealed record OnboardingReadinessShaping(
    bool TenantScope, bool CanViewBilling, IReadOnlySet<Guid>? AuthorizedBranchIds);

/// <summary>The module facts one readiness answer is derived from. Every
/// fact is read fresh by the service; the composer is pure so the
/// scenario matrix is testable without a database.</summary>
internal sealed record OnboardingReadinessFacts(
    bool EmailConfirmed,
    Guid? TenantId,
    string? TenantStatus,
    StoreReadinessDto? Store,
    SubscriptionStateSummaryDto? Subscription,
    CatalogMenuSummaryDto? Menu,
    OnboardingReadinessShaping Shaping);

/// <summary>
/// OB-03 composition: orders the requirements once, server-side, applies
/// conditionality (delivery only when enabled; payment detail only behind
/// subscription.view), and derives nextStep / setupComplete / tradingNow.
/// No rule is re-implemented here: branch/store legs come from Store's
/// completeness codes, plan state from Subscription's summary, menu legs
/// from Catalog's summary, trading legs from Store's eligibility verdicts.
/// </summary>
internal static class OnboardingReadinessComposer
{
    private const string Satisfied = OnboardingRequirementStates.Satisfied;
    private const string Missing = OnboardingRequirementStates.Missing;
    private const string PendingReview = OnboardingRequirementStates.PendingReview;
    private const string NotApplicable = OnboardingRequirementStates.NotApplicable;
    private const string Blocked = OnboardingRequirementStates.Blocked;

    private static OnboardingRequirement Req(
        string key, string state, string label,
        IReadOnlyList<string>? codes = null, string? detail = null)
        => new(key, state, label, codes ?? Array.Empty<string>(), detail);

    public static OnboardingReadiness Compose(OnboardingReadinessFacts facts)
    {
        var shaping = facts.Shaping;
        var scope = shaping.TenantScope
            ? OnboardingReadinessScopes.Tenant
            : OnboardingReadinessScopes.BranchPartial;
        var requirements = new List<OnboardingRequirement>();
        var warnings = new List<OnboardingReadinessWarning>();

        // Account + business: the two legs that precede any tenant data.
        requirements.Add(Req("account.verified",
            facts.EmailConfirmed ? Satisfied : Missing,
            "Confirm your email",
            detail: facts.EmailConfirmed ? null
                : "Open the confirmation link we emailed you, then come back."));
        if (!facts.EmailConfirmed || facts.TenantId is null)
        {
            requirements.Add(Req("business.created",
                facts.EmailConfirmed ? Missing : Blocked, "Create your business"));
            return Finish(facts, scope, requirements, warnings,
                setupComplete: false, tradingNow: false, plan: null,
                branches: Array.Empty<OnboardingBranchReadiness>());
        }

        // Tenant-level blocker: suspended/archived/pending is not "ready"
        // and no setup step fixes it — support/platform action only.
        var tenantBlocked = facts.TenantStatus is not null
            && !string.Equals(facts.TenantStatus, "Active", StringComparison.OrdinalIgnoreCase);
        requirements.Add(Req("business.created",
            tenantBlocked ? Blocked : Satisfied, "Create your business",
            detail: tenantBlocked
                ? $"This business is {facts.TenantStatus!.ToLowerInvariant()} and cannot trade or finish setup. Contact support."
                : null));
        if (tenantBlocked)
        {
            warnings.Add(new OnboardingReadinessWarning(
                "tenant." + facts.TenantStatus!.ToLowerInvariant(),
                "This business is not active. Contact support to restore it."));
            return Finish(facts, scope, requirements, warnings,
                setupComplete: false, tradingNow: false,
                plan: PlanProjection(facts), branches: BranchProjection(facts, null));
        }

        var store = facts.Store;
        var subscription = facts.Subscription;
        var menu = facts.Menu ?? CatalogMenuSummaryDto.None;
        var main = store?.Branches.FirstOrDefault(b => b.BranchId == store.MainBranchId);
        var mainVisible = main is not null
            && (shaping.AuthorizedBranchIds is null || shaping.AuthorizedBranchIds.Contains(main.BranchId));
        var mainMissing = main?.Missing.Select(m => m.Code).ToHashSet() ?? new HashSet<string>();
        bool MainMissing(string code) => mainMissing.Contains(code);

        // Store legs.
        requirements.Add(Req("store.created",
            store is null ? Missing : Satisfied, "Create your shop"));
        requirements.Add(Req("store.contact",
            store is null ? Blocked
                : store.Missing.Any(m => m.Code == StoreMissingCodes.StoreContact) ? Missing : Satisfied,
            "Add shop contact numbers",
            store?.Missing.Select(m => m.Code).ToArray()));

        // Plan leg: entitled is the requirement; pending-review is the
        // platform's move and only billing viewers may see that state.
        var entitled = subscription?.IsEntitled ?? false;
        var planState = entitled ? Satisfied
            : shaping.CanViewBilling && subscription?.State == SubscriptionStates.PendingReview
                ? PendingReview
                : Missing;
        requirements.Add(Req("plan.entitled", planState, "Choose a plan that is on",
            detail: planState switch
            {
                PendingReview => "Your payment is being checked. We will switch your plan on once it is verified.",
                Missing when shaping.CanViewBilling
                    && subscription?.State == SubscriptionStates.PendingPayment
                    => "Your plan is chosen — pay for it to switch it on.",
                Missing => "Your shop needs a plan that is on before it can take orders.",
                _ => null,
            }));

        // Branch legs (main branch is the onboarding subject; other
        // branches are listed with their own codes, never blocking when
        // the main branch is complete).
        string BranchLegState(bool legMissing)
            => store is null || main is null || !mainVisible ? Blocked
                : legMissing ? Missing : Satisfied;
        requirements.Add(Req("branch.exists",
            store is null ? Blocked
                : main is null ? Missing
                : !mainVisible ? Blocked : Satisfied,
            "Add your main branch"));
        requirements.Add(Req("branch.address",
            BranchLegState(MainMissing(StoreMissingCodes.BranchAddress)),
            "Add the branch address",
            CodesIf(main, mainVisible, StoreMissingCodes.BranchAddress)));
        requirements.Add(Req("branch.pin",
            BranchLegState(MainMissing(StoreMissingCodes.BranchPin)),
            "Place the branch on the map",
            CodesIf(main, mainVisible, StoreMissingCodes.BranchPin)));
        requirements.Add(Req("branch.contact",
            BranchLegState(MainMissing(StoreMissingCodes.BranchContact)),
            "Add branch contact numbers",
            CodesIf(main, mainVisible, StoreMissingCodes.BranchContact)));
        requirements.Add(Req("branch.hours",
            BranchLegState(MainMissing(StoreMissingCodes.BranchHours)),
            "Set opening hours",
            CodesIf(main, mainVisible, StoreMissingCodes.BranchHours)));
        requirements.Add(Req("branch.channel",
            BranchLegState(MainMissing(StoreMissingCodes.BranchChannel)),
            "Choose ways customers can order",
            CodesIf(main, mainVisible, StoreMissingCodes.BranchChannel)));

        // Conditional delivery: not-applicable while delivery is off.
        // Coverage blocks setup when delivery is the only channel, or
        // while the branch is not yet Active (the activation gate will
        // refuse). On an Active branch trading through other channels it
        // is a warning — delivery trading is broken, setup is not undone.
        var deliveryEnabled = main?.DeliveryEnabled ?? false;
        var coverageMissing = MainMissing(StoreMissingCodes.BranchDeliveryCoverage);
        var otherChannel = main is not null
            && (main.DineInEnabled || main.TakeawayEnabled || main.WhatsAppOrderingEnabled);
        var coverageBlocks = coverageMissing
            && (!otherChannel || main!.Status != StoreBranchStatus.Active);
        requirements.Add(Req("branch.delivery_coverage",
            store is null || main is null || !mainVisible ? Blocked
                : !deliveryEnabled ? NotApplicable
                : coverageMissing ? Missing : Satisfied,
            "Set your delivery area",
            CodesIf(main, mainVisible, StoreMissingCodes.BranchDeliveryCoverage),
            coverageMissing && !coverageBlocks && mainVisible
                ? "Delivery is on but its area is not set, so delivery orders cannot be taken. Your other ordering ways still work."
                : null));
        if (coverageMissing && !coverageBlocks && mainVisible)
            warnings.Add(new OnboardingReadinessWarning("branch.delivery_coverage",
                "Delivery is on but its area is not set, so delivery orders cannot be taken."));

        requirements.Add(Req("branch.payment_method",
            BranchLegState(MainMissing(StoreMissingCodes.BranchPaymentMethod)),
            "Choose how customers pay",
            CodesIf(main, mainVisible, StoreMissingCodes.BranchPaymentMethod)));

        // Menu legs. Category and sellable-item describe the draft the
        // owner is building; published requires a live sellable item in
        // an active named section (Catalog's count) — unsectioned-only
        // publication does not complete first-menu setup.
        var draftNoSellable = menu.DraftProblemCodes.Contains("catalog.publish_no_sellable_items");
        requirements.Add(Req("menu.category",
            store is null ? Blocked : menu.HasActiveSection ? Satisfied : Missing,
            "Add a food category"));
        requirements.Add(Req("menu.sellable_item",
            store is null ? Blocked
                : menu.SellablePublishedItemCount > 0 || (menu.HasMenu && !draftNoSellable)
                    ? Satisfied : Missing,
            "Add your first food",
            draftNoSellable ? new[] { "catalog.publish_no_sellable_items" } : null));
        requirements.Add(Req("menu.published",
            store is null ? Blocked
                : menu.IsPublished && menu.SellablePublishedItemCount > 0 ? Satisfied : Missing,
            "Put your menu live",
            detail: menu.IsPublished && menu.SellablePublishedItemCount == 0
                ? "Your live menu has no food in a category that customers can order."
                : null));

        // Activation legs (setup-complete does not imply these).
        requirements.Add(Req("store.active",
            store is null ? Blocked
                : store.Status == StoreStatus.Active ? Satisfied : Missing,
            "Open your shop"));
        requirements.Add(Req("branch.active",
            store is null || main is null || !mainVisible ? Blocked
                : main.Status == StoreBranchStatus.Active ? Satisfied : Missing,
            "Open your main branch"));
        requirements.Add(Req("storefront.visible",
            store is null || store.Status != StoreStatus.Active ? Blocked
                : store.IsPublic ? Satisfied : Missing,
            "Show your shop online"));

        // Trading leg: any main-branch channel eligible right now.
        // Delivery folds coverage in (see OnboardingChannelReadiness).
        var channels = ChannelProjection(store, main, coverageMissing);
        var anyEligible = channels.Any(c => c.IsEligible);
        requirements.Add(Req("ordering.eligible",
            store is null || main is null || !mainVisible ? Blocked
                : anyEligible ? Satisfied : Missing,
            "Taking orders now",
            detail: anyEligible ? null
                : "No ordering way is open right now (check opening hours and that the shop and branch are open)."));

        // Warnings — never blockers.
        if (store is not null && !store.HasLogo)
            warnings.Add(new OnboardingReadinessWarning("store.no_logo",
                "Add a logo so customers recognise your shop."));
        if (menu.IsPublished && menu.HasUnpublishedChanges)
            warnings.Add(new OnboardingReadinessWarning("menu.unpublished_changes",
                "You have menu changes that are not live yet."));
        if (menu.IsPublished && menu.DraftProblemCodes.Count > 0)
            warnings.Add(new OnboardingReadinessWarning("menu.draft_problems",
                "Your draft menu has problems to fix before you can put changes live."));
        if (menu.ServingWarning is not null)
            warnings.Add(new OnboardingReadinessWarning("menu.serving_warning", menu.ServingWarning));
        if (store is not null && main is not null && main.Missing.Count == 0
            && store.Branches.Any(b => b.BranchId != main.BranchId
                && b.Status != StoreBranchStatus.Closed && b.Missing.Count > 0
                && (shaping.AuthorizedBranchIds is null
                    || shaping.AuthorizedBranchIds.Contains(b.BranchId))))
            warnings.Add(new OnboardingReadinessWarning("branch.other_incomplete",
                "Another branch still needs finishing before it can open."));
        if (shaping.CanViewBilling && subscription is not null)
        {
            if (subscription.State == SubscriptionStates.PastDueGrace)
                warnings.Add(new OnboardingReadinessWarning("plan.past_due_grace",
                    "Your plan payment is overdue. Pay soon to keep your shop taking orders."));
            else if (entitled && subscription.InvoiceOutstanding)
                warnings.Add(new OnboardingReadinessWarning("plan.invoice_outstanding",
                    "A plan bill is waiting to be paid."));
        }

        // Setup-complete (§G): verified + business + store contact +
        // entitled + main branch complete (delivery coverage per the
        // conditional rule above) + published sellable menu. Activation
        // is NOT part of it.
        var branchComplete = main is not null && mainVisible
            && main.Missing.All(m => m.Code == StoreMissingCodes.BranchDeliveryCoverage
                && !coverageBlocks);
        var setupComplete = store is not null
            && store.Missing.Count == 0
            && entitled
            && branchComplete
            && menu.IsPublished && menu.SellablePublishedItemCount > 0;
        var tradingNow = setupComplete
            && store!.Status == StoreStatus.Active && store.IsPublic
            && main!.Status == StoreBranchStatus.Active
            && anyEligible;

        return Finish(facts, scope, requirements, warnings,
            shaping.TenantScope ? setupComplete : null,
            shaping.TenantScope ? tradingNow : null,
            PlanProjection(facts), BranchProjection(facts, channels),
            deliveryCoverageBlocks: coverageBlocks);
    }

    // Branch-partial callers who cannot see the main branch get the
    // blocked state only — never the main branch's missing codes.
    private static string[]? CodesIf(StoreBranchReadinessDto? main, bool mainVisible, string code)
        => mainVisible && main is not null && main.Missing.Any(m => m.Code == code)
            ? new[] { code } : null;

    private static OnboardingPlanReadiness? PlanProjection(OnboardingReadinessFacts facts)
    {
        var subscription = facts.Subscription;
        if (subscription is null) return null;
        return facts.Shaping.CanViewBilling
            ? new OnboardingPlanReadiness(subscription.IsEntitled,
                subscription.EffectiveStatus?.ToString(), subscription.State,
                subscription.InvoiceOutstanding, subscription.PaymentPendingReview)
            : new OnboardingPlanReadiness(subscription.IsEntitled,
                subscription.EffectiveStatus?.ToString());
    }

    private static IReadOnlyList<OnboardingChannelReadiness> ChannelProjection(
        StoreReadinessDto? store, StoreBranchReadinessDto? main, bool coverageMissing)
    {
        if (store is null || main is null) return Array.Empty<OnboardingChannelReadiness>();
        return store.MainBranchChannels.Select(v => new OnboardingChannelReadiness(
            v.Channel.ToString(), v.IsConfigured, v.IsOpen,
            v.IsEligible && !(v.Channel == BranchChannel.Delivery && coverageMissing))).ToArray();
    }

    private static IReadOnlyList<OnboardingBranchReadiness> BranchProjection(
        OnboardingReadinessFacts facts,
        IReadOnlyList<OnboardingChannelReadiness>? mainChannels)
    {
        var store = facts.Store;
        if (store is null) return Array.Empty<OnboardingBranchReadiness>();
        var authorized = facts.Shaping.AuthorizedBranchIds;
        return store.Branches
            .Where(b => authorized is null || authorized.Contains(b.BranchId))
            .Select(b => new OnboardingBranchReadiness(
                b.BranchId, b.Name, b.IsMain, b.Status.ToString(),
                b.Missing.Select(m => m.Code).ToArray(),
                b.BranchId == store.MainBranchId ? mainChannels : null))
            .ToArray();
    }

    private static OnboardingReadiness Finish(
        OnboardingReadinessFacts facts, string scope,
        List<OnboardingRequirement> requirements,
        List<OnboardingReadinessWarning> warnings,
        bool? setupComplete, bool? tradingNow,
        OnboardingPlanReadiness? plan,
        IReadOnlyList<OnboardingBranchReadiness> branches,
        bool deliveryCoverageBlocks = true)
    {
        // nextStep: first setup leg needing action. ordering.eligible is
        // a trading fact (closed at night is not a setup step) and a
        // non-blocking delivery-coverage gap is a warning, so both are
        // skipped. Blocked legs skip to their predecessor by ordering.
        string? nextStep = null;
        foreach (var requirement in requirements)
        {
            if (requirement.Key == "ordering.eligible") continue;
            if (requirement.Key == "branch.delivery_coverage" && !deliveryCoverageBlocks) continue;
            if (requirement.State is Missing or PendingReview)
            {
                nextStep = requirement.Key;
                break;
            }
            if (requirement.State == Blocked && requirement.Key == "business.created")
                break; // tenant blocker: no owner step fixes it
        }
        // Branch-partial without the main branch in view cannot name a
        // branch step truthfully; earlier legs still can.
        if (!facts.Shaping.TenantScope && nextStep is not null
            && nextStep.StartsWith("branch.", StringComparison.Ordinal)
            && branches.All(b => !b.IsMain))
            nextStep = null;

        return new OnboardingReadiness(
            facts.TenantId, facts.TenantStatus, scope,
            setupComplete, tradingNow, nextStep,
            requirements, warnings, plan, branches);
    }
}
