using System.Globalization;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

// Launch-data readiness checker (MVP-01 / OB-13, owner-approved
// 2026-12-17): a pass/fail list over the catalogue data a fresh
// tenant would buy, so an entitled-but-unusable plan can never pass
// silently. It invents nothing: every value it reports is read from the
// seeded rows, and a missing value is named as missing — the owner
// supplies the real launch data (OB-13), this only proves whether it is
// there. The one write is the placeholder-price acknowledgement: a
// platform admin may confirm a plan's seed prices ARE the real prices
// (audited against the effective version) instead of being forced to
// publish a different price to clear the check. Support contacts are
// frontend site config, so the client appends that leg to this list;
// everything backend-owned is here.
public sealed partial class SubscriptionService
{
    // The launch-pack seed prices (D-122) are documented placeholders
    // pending the owner's pricing decision. A sellable plan still
    // carrying its seed price pair is flagged until the prices are
    // confirmed real — either by publishing a version with different
    // prices, or by a platform admin acknowledging (audited, per
    // effective version) that the seed pair IS the intended price.
    // Placeholder prices must never launch unnoticed, but a confirmed
    // price must not be forced to change just to clear the check.
    private const string PriceConfirmedOperation = "plan.price_confirmed";
    private static readonly IReadOnlyDictionary<string, (decimal Monthly, decimal Annual)> PlaceholderSeedPrices =
        new Dictionary<string, (decimal, decimal)>(StringComparer.OrdinalIgnoreCase)
        {
            ["STARTER"] = (2999m, 29990m),
            ["GROWTH"] = (5999m, 59990m),
            ["PRO"] = (11999m, 119990m),
        };

    public async Task<SubscriptionResult<LaunchReadinessDto>> GetLaunchReadinessAsync(CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<LaunchReadinessDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied)
            return denied;
        var now = UtcNow;
        var checks = new List<LaunchCheckDto>();

        var features = await _db.Features.AsNoTracking().ToListAsync(ct);
        checks.Add(FeatureCatalogueCheck(features));

        var plans = await _db.Plans.AsNoTracking()
            .Include(x => x.Versions).ThenInclude(x => x.Entitlements)
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name)
            .ToListAsync(ct);
        // Sellable = what a new business can actually choose today:
        // published, public, with a published version already in effect
        // (the same effective-version rule the purchase path enforces).
        var sellable = plans
            .Where(p => p.Status == PlanStatus.Published && p.Visibility == PlanVisibility.Public)
            .Select(p => (Plan: p, Version: EffectiveVersion(p, now)))
            .Where(x => x.Version is not null)
            .Select(x => (x.Plan, Version: x.Version!))
            .ToList();
        checks.Add(new LaunchCheckDto(
            "plans.published",
            "Plans a new business can choose",
            sellable.Count > 0,
            sellable.Count > 0
                ? $"{sellable.Count} published public plan(s) in effect: {string.Join(", ", sellable.Select(x => x.Plan.Name))}."
                : plans.Count == 0
                    ? "No plans exist yet. Seed or create the launch plans, then publish them — a new business cannot choose a plan until then."
                    : $"{plans.Count} plan(s) exist, but none is published, public and in effect yet — a new business cannot choose a plan. Publish a public plan version with an effective date that has arrived."));

        // D-175 (R-05): the default plan new shops are auto-assigned
        // must be set and eligible, or launch signups strand in
        // setup-pending. Same eligibility rule as assignment.
        checks.Add(await DefaultPlanReadinessCheckAsync(ct));

        var acknowledgedVersionIds = await AcknowledgedPriceVersionIdsAsync(
            sellable.Select(x => x.Version.Id).ToArray(), ct);
        foreach (var (plan, version) in sellable)
        {
            checks.Add(PlanEntitlementsCheck(plan, version));
            checks.Add(PlanPriceCheck(plan, version,
                acknowledgedVersionIds.Contains(version.Id)));
        }

        // Payment methods: a business needs ONE working way to pay.
        // Any one active, complete method passes the leg; the other
        // methods are warnings (visible, non-blocking) — an operator
        // who only accepts bank transfer is launch-ready. With no
        // usable method at all, every line fails.
        var instructions = await _db.PaymentInstructions.AsNoTracking().ToListAsync(ct);
        var methods = new[]
        {
            (PaymentMethod.BankTransfer, "Bank transfer"),
            (PaymentMethod.JazzCash, "JazzCash"),
            (PaymentMethod.Easypaisa, "Easypaisa"),
        }.Select(m =>
        {
            var row = instructions.FirstOrDefault(x =>
                string.Equals(x.Method, m.Item1.ToString(), StringComparison.OrdinalIgnoreCase));
            var usable = row is { Active: true }
                && !string.IsNullOrWhiteSpace(row.AccountTitle)
                && !string.IsNullOrWhiteSpace(row.AccountNumber);
            return (Method: m.Item1, Label: m.Item2, Row: row, Usable: usable);
        }).ToArray();
        var anyUsable = methods.Any(m => m.Usable);
        foreach (var (method, label, row, usable) in methods)
        {
            checks.Add(new LaunchCheckDto(
                $"payment-instructions.{method}",
                $"Payment instructions: {label}",
                usable,
                usable
                    ? $"Active {label} instructions are shown to businesses (account title: {row!.AccountTitle.Trim()})."
                    : row is null
                        ? $"No {label} payment instructions are saved — businesses choosing {label} would not know where to send money."
                            + (anyUsable ? " Another payment method is active, so this does not block launch." : "")
                        : !row.Active
                            ? $"{label} payment instructions exist but are switched off, so businesses never see them."
                                + (anyUsable ? " Another payment method is active, so this does not block launch." : "")
                            : $"{label} payment instructions are missing the account title or account number."
                                + (anyUsable ? " Another payment method is active, so this does not block launch." : ""),
                Warning: !usable && anyUsable));
        }

        return SubscriptionResult<LaunchReadinessDto>.Success(
            new LaunchReadinessDto(checks.All(x => x.Passed || x.Warning), checks, now));
    }

    /// <summary>Platform admin confirms a sellable plan's seed prices are
    /// the real prices (MVP-01 acknowledgement path). Audited against the
    /// effective version, so publishing a newer version re-opens the
    /// question for that version; idempotent for the same version.</summary>
    public async Task<SubscriptionResult<LaunchReadinessDto>> AcknowledgePlanPricesAsync(
        string planCode, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<LaunchReadinessDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied)
            return denied;
        var code = planCode?.Trim() ?? "";
        var plan = await _db.Plans.AsNoTracking().Include(x => x.Versions)
            .FirstOrDefaultAsync(x => x.Code == code, ct);
        // Plan codes are stored as created (seed codes are upper-case);
        // fall back to a case-insensitive match for hand-typed codes.
        plan ??= (await _db.Plans.AsNoTracking().Include(x => x.Versions).ToListAsync(ct))
            .FirstOrDefault(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));
        var version = plan is null ? null : EffectiveVersion(plan, UtcNow);
        if (plan is null || plan.Status != PlanStatus.Published
            || plan.Visibility != PlanVisibility.Public || version is null)
            return Fail<LaunchReadinessDto>("subscription.not_found",
                "That plan is not a published public plan in effect, so there are no launch prices to confirm.", 404);
        if (!PlaceholderSeedPrices.TryGetValue(plan.Code, out var seed)
            || version.MonthlyPrice != seed.Monthly || version.AnnualPrice != seed.Annual)
            return Fail<LaunchReadinessDto>("subscription.validation",
                "This plan's prices do not match the placeholder seed prices, so there is nothing to acknowledge — the price check already judges them as real prices.");
        var already = await AcknowledgedPriceVersionIdsAsync(new[] { version.Id }, ct);
        if (!already.Contains(version.Id))
        {
            await AddAuditAsync(null, PriceConfirmedOperation, "plan-version", version.Id,
                $"Platform admin confirmed the launch prices for plan {plan.Code} are real: "
                + $"{Money(version.MonthlyPrice, version.Currency)}/month, "
                + $"{Money(version.AnnualPrice, version.Currency)}/year "
                + "(equal to the placeholder seed pair, acknowledged as intended).", ct);
            await _db.SaveChangesAsync(ct);
        }
        return await GetLaunchReadinessAsync(ct);
    }

    private async Task<HashSet<Guid>> AcknowledgedPriceVersionIdsAsync(
        IReadOnlyCollection<Guid> versionIds, CancellationToken ct)
    {
        if (versionIds.Count == 0) return new HashSet<Guid>();
        var entityIds = versionIds.Select(id => id.ToString("N")).ToArray();
        // IgnoreQueryFilters is required, not optional: the acknowledgement
        // audit row is a platform row (TenantId = null) and the audit set's
        // fail-closed filter (CurrentTenantId != null && TenantId ==
        // CurrentTenantId) hides platform rows from every context, so
        // without the bypass an acknowledgement was written but never
        // honoured. Safe here: both callers sit behind the platform-manage
        // guard and the query is scoped to this operation + version ids —
        // the same bypass every other platform audit reader uses.
        var rows = await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Operation == PriceConfirmedOperation
                && x.EntityType == "plan-version" && entityIds.Contains(x.EntityId))
            .Select(x => x.EntityId)
            .ToListAsync(ct);
        return rows.Select(id => Guid.TryParseExact(id, "N", out var guid) ? guid : Guid.Empty)
            .Where(id => id != Guid.Empty).ToHashSet();
    }

    private static SubscriptionPlanVersion? EffectiveVersion(SubscriptionPlan plan, DateTime now)
        => plan.Versions
            .Where(v => v.Status == PlanStatus.Published && v.EffectiveAtUtc <= now)
            .OrderByDescending(v => v.VersionNumber)
            .FirstOrDefault();

    // OB-13: all registry features created, active, stored with the
    // kind the code reads — a missing/inactive/wrong-kind feature makes
    // every plan value for that key grant nothing.
    private static LaunchCheckDto FeatureCatalogueCheck(IReadOnlyList<SubscriptionFeature> features)
    {
        var byKey = features.ToDictionary(x => x.Key, StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        foreach (var known in KnownEntitlementKeys.All)
        {
            if (!byKey.TryGetValue(known.Key, out var row))
                problems.Add($"{known.Name} ({known.Key}) is not created");
            else if (!row.Active)
                problems.Add($"{known.Name} ({known.Key}) is switched off");
            else if (row.Type != known.Type)
                problems.Add($"{known.Name} ({known.Key}) is stored as {row.Type} but the app reads it as {known.Type}");
        }
        return new LaunchCheckDto(
            "features.catalogue",
            $"All {KnownEntitlementKeys.All.Count} plan features created",
            problems.Count == 0,
            problems.Count == 0
                ? $"All {KnownEntitlementKeys.All.Count} features the app reads exist and are switched on."
                : $"Not ready: {string.Join("; ", problems)}. Create or switch on each feature before selling plans.");
    }

    // Every known key explicitly set on the sellable version, with the
    // values spelled out, plus the usability legs a present-but-empty
    // value would still break (0 branches/employees grants none;
    // delivery on with 0 delivery areas can take no delivery order; no
    // ordering channel on can take no order at all). An explicit
    // Boolean "off" is a real plan choice and passes as set.
    private static LaunchCheckDto PlanEntitlementsCheck(SubscriptionPlan plan, SubscriptionPlanVersion version)
    {
        var byKey = version.Entitlements.ToDictionary(x => x.FeatureKey, StringComparer.OrdinalIgnoreCase);
        var values = new List<string>();
        var problems = new List<string>();
        foreach (var known in KnownEntitlementKeys.All)
        {
            if (!byKey.TryGetValue(known.Key, out var row) || !HasExplicitValue(row, known.Type))
            {
                problems.Add($"{known.Name} ({known.Key}) is not set");
                values.Add($"{known.Name}: not set");
                continue;
            }
            values.Add($"{known.Name}: {FormatValue(row, known.Type)}");
            if (known.Type == EntitlementType.Numeric && !row.Unlimited && row.NumericValue <= 0
                && known.Key is KnownEntitlementKeys.StoreMaxBranches
                    or KnownEntitlementKeys.StoreMaxEmployeesPerBranch)
                problems.Add($"{known.Name} ({known.Key}) is 0, so shops on this plan get none");
        }
        var deliveryOn = IsOn(byKey, KnownEntitlementKeys.OrderingDelivery);
        if (deliveryOn && byKey.TryGetValue(KnownEntitlementKeys.DeliveryMaxZonesPerBranch, out var zones)
            && HasExplicitValue(zones, EntitlementType.Numeric) && !zones.Unlimited && zones.NumericValue <= 0)
            problems.Add("Delivery ordering is on but Delivery areas per branch "
                + $"({KnownEntitlementKeys.DeliveryMaxZonesPerBranch}) is 0, so no delivery order can be placed");
        if (!IsOn(byKey, KnownEntitlementKeys.OrderingDineIn)
            && !IsOn(byKey, KnownEntitlementKeys.OrderingTakeaway)
            && !IsOn(byKey, KnownEntitlementKeys.OrderingWhatsApp)
            && !deliveryOn)
            problems.Add("no ordering channel (dine-in, takeaway, WhatsApp or delivery) is switched on");
        return new LaunchCheckDto(
            $"plan.{plan.Code}.entitlements",
            $"Plan “{plan.Name}” features",
            problems.Count == 0,
            problems.Count == 0
                ? $"All {KnownEntitlementKeys.All.Count} features are set — {string.Join("; ", values)}."
                : $"Not ready: {string.Join("; ", problems)}. Current values — {string.Join("; ", values)}.");
    }

    private static LaunchCheckDto PlanPriceCheck(
        SubscriptionPlan plan, SubscriptionPlanVersion version, bool pricesAcknowledged)
    {
        var problems = new List<string>();
        if (version.MonthlyPrice <= 0)
            problems.Add("the monthly price is not set (0 or less)");
        if (version.AnnualPrice <= 0)
            problems.Add("the annual price is not set (0 or less)");
        if (string.IsNullOrWhiteSpace(version.Currency))
            problems.Add("the currency is not set");
        var matchesSeed = PlaceholderSeedPrices.TryGetValue(plan.Code, out var seed)
            && version.MonthlyPrice == seed.Monthly && version.AnnualPrice == seed.Annual;
        if (matchesSeed && !pricesAcknowledged)
            problems.Add("the prices still match the launch-pack placeholder seed "
                + $"({Money(seed.Monthly, version.Currency)}/month, {Money(seed.Annual, version.Currency)}/year) — "
                + "publish a version with the real prices, or confirm these prices are real "
                + "with “These prices are correct”");
        return new LaunchCheckDto(
            $"plan.{plan.Code}.price",
            $"Plan “{plan.Name}” price",
            problems.Count == 0,
            problems.Count == 0
                ? $"{Money(version.MonthlyPrice, version.Currency)}/month, {Money(version.AnnualPrice, version.Currency)}/year; "
                    + $"trial {version.TrialDays} day(s), grace {version.GracePeriodDays} day(s)."
                    + (matchesSeed
                        ? " These equal the placeholder seed prices and were confirmed as the real prices by a platform admin."
                        : "")
                : $"Not ready: {string.Join("; ", problems)}. "
                    + $"Current: {Money(version.MonthlyPrice, version.Currency)}/month, "
                    + $"{Money(version.AnnualPrice, version.Currency)}/year; "
                    + $"trial {version.TrialDays} day(s), grace {version.GracePeriodDays} day(s).",
            AcknowledgePlanCode: matchesSeed && !pricesAcknowledged ? plan.Code : null);
    }

    private static bool HasExplicitValue(PlanEntitlement row, EntitlementType type)
        => type == EntitlementType.Boolean
            ? row.BooleanValue is not null
            : row.Unlimited || row.NumericValue is not null;

    private static bool IsOn(IReadOnlyDictionary<string, PlanEntitlement> byKey, string key)
        => byKey.TryGetValue(key, out var row) && row.BooleanValue == true;

    private static string FormatValue(PlanEntitlement row, EntitlementType type)
        => type == EntitlementType.Boolean
            ? row.BooleanValue == true ? "on" : "off"
            : row.Unlimited
                ? "unlimited"
                : row.NumericValue!.Value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Money(decimal amount, string? currency)
        => $"{(string.IsNullOrWhiteSpace(currency) ? "?" : currency.Trim())} "
            + amount.ToString("0.##", CultureInfo.InvariantCulture);
}
