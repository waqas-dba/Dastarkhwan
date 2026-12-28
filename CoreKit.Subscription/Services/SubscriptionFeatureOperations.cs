using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Validation;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Feature-catalogue editing (Lane D, 2026-12-10). Until now a feature
/// could be created and activated/deactivated but never corrected: a typo
/// in the name, a wrong unit, or "shown on pricing" left off at creation
/// was permanent, and the duplicate-key rule blocked recreating it. The
/// key and the kind (Boolean/Numeric) stay immutable — plan entitlements
/// and consuming modules address features by key and interpret values by
/// kind — while name, description, unit, pricing visibility and
/// unlimited-allowed are editable. Turning unlimited-allowed off does not
/// rewrite existing plan versions (published versions are immutable);
/// it only stops new draft entitlements from choosing unlimited.
/// </summary>
public sealed partial class SubscriptionService
{
    public async Task<SubscriptionResult<FeatureDto>> UpdateFeatureAsync(
        string key, UpdateFeatureRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<FeatureDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (request is null) return Fail<FeatureDto>("subscription.validation", "Feature details are required.");
        if (await FirstValidationErrorAsync(new UpdateFeatureRequestValidator(), request, ct) is { } shapeError)
            return Fail<FeatureDto>("subscription.validation", shapeError);
        if (string.IsNullOrWhiteSpace(key)) return Fail<FeatureDto>("subscription.validation", "Feature key is required.");
        var row = await _db.Features.FirstOrDefaultAsync(x => x.Key == key.Trim().ToLowerInvariant(), ct);
        if (row is null) return Fail<FeatureDto>("subscription.not_found", "Feature was not found.", 404);
        // Kind truth (feature/plan gap program): kind is immutable, and for
        // a known key the registry kind is the only kind the consuming code
        // understands. A request asserting a different kind, or a stored
        // row whose kind already disagrees with the registry (legacy data
        // created before the registry), is refused outright instead of
        // letting the edit bless a feature that can never grant anything.
        if (request.Type is { } asserted && asserted != row.Type)
            return Fail<FeatureDto>("subscription.feature_kind_mismatch",
                $"Feature '{row.Key}' is a {row.Type} feature and its kind cannot be changed to {asserted}. Delete it (when unused) and recreate it, or create a different key.", 409);
        if (KnownEntitlementKeys.TryGet(row.Key, out var known) && known.Type != row.Type)
            return Fail<FeatureDto>("subscription.feature_kind_mismatch",
                $"Feature '{row.Key}' is stored as {row.Type} but the application reads it as {known.Type}, so it can never take effect. Remove it from every plan, delete it, and recreate it as {known.Type}.", 409);
        // REV-R2-06: a legacy unknown/custom key (pre-registry data)
        // must not be edited INTO mandatory or publicly displayed —
        // creation refuses unknown keys outright (T6-01) because they
        // enforce nothing, yet the edit path let one become a mandate
        // every plan must carry or a pricing-page promise. Renaming it
        // or switching those flags OFF stays allowed, so legacy rows
        // can still be cleaned up and deleted.
        if (!KnownEntitlementKeys.IsKnown(row.Key) && (request.Mandatory || request.PubliclyDisplayed))
            return Fail<FeatureDto>("subscription.feature_key_unknown",
                $"Feature '{row.Key}' is not a key the application reads, so it cannot be made mandatory or shown on pricing. Switch those off, or delete it and use one of the known keys instead.", 409);

        // D-175: kitchen.display stays Mandatory=false (see
        // CreateFeatureAsync) — the edit path must not bless what
        // creation refuses.
        if (row.Key == KnownEntitlementKeys.KitchenDisplay && request.Mandatory)
            return Fail<FeatureDto>("subscription.feature_mandatory_not_allowed",
                "Kitchen board cannot be a mandatory feature: plans must be able to leave it out. Switch mandatory off.", 409);

        // Same shape rules as creation (name/unit/description limits),
        // validated through the one FeatureInputValidator with the stored
        // key/kind, so create and edit can never drift apart.
        var input = new FeatureInput(row.Key, request.Name, request.Description, row.Type,
            request.Unit, request.PubliclyDisplayed, request.UnlimitedAllowed, request.Mandatory);
        if (await FirstValidationErrorAsync(new FeatureInputValidator(), input, ct) is { } validation)
            return Fail<FeatureDto>("subscription.validation", validation);
        // B2: switching mandatory ON is guarded like creating a mandatory
        // feature — live plans must already include it, so the flag can
        // never silently make a published plan unassignable. Switching it
        // off, and editing an already-mandatory feature, stay free.
        if (request.Mandatory && !row.Mandatory)
        {
            var blocking = await PlansBlockingMandatoryAsync(row.Key, row.Type, ct);
            if (blocking.Count > 0)
                return Fail<FeatureDto>("subscription.feature_mandatory_blocked", MandatoryBlockedMessage(row.Key, blocking), 409);
        }

        row.Name = request.Name.Trim();
        row.Description = CleanDescription(request.Description);
        row.Unit = string.IsNullOrWhiteSpace(request.Unit) ? null : request.Unit.Trim();
        row.PubliclyDisplayed = request.PubliclyDisplayed;
        row.UnlimitedAllowed = request.UnlimitedAllowed && row.Type == EntitlementType.Numeric;
        row.Mandatory = request.Mandatory;
        await AddAuditAsync(null, "feature.updated", "feature", Guid.Empty, row.Key, ct);
        await _db.SaveChangesAsync(ct);
        NotifyFeatureEntitlementChanged(row.Key);
        return SubscriptionResult<FeatureDto>.Success(await ToFeatureDtoWithUsageAsync(row, ct));
    }

    /// <summary>The known-entitlement-key registry, for the plan designer:
    /// exactly the keys application code reads, with the kind each must be
    /// created as. Readable by subscription management OR feature-flag
    /// management (flag administration picks entitlement dependencies
    /// from this list); every other subscription surface stays
    /// subscriptions-only.</summary>
    public async Task<SubscriptionResult<IReadOnlyList<KnownEntitlementKeyDto>>> ListKnownEntitlementKeysAsync(CancellationToken ct = default)
    {
        if (await GuardPlatformAnyAsync<IReadOnlyList<KnownEntitlementKeyDto>>(ct,
                SubscriptionPermissionNames.PlatformManage,
                SubscriptionPermissionNames.FeatureFlagsManageAlternative) is { } denied) return denied;
        return SubscriptionResult<IReadOnlyList<KnownEntitlementKeyDto>>.Success(KnownEntitlementKeys.All);
    }

    public async Task<SubscriptionResult<FeatureDto>> GetFeatureAsync(string key, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<FeatureDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (string.IsNullOrWhiteSpace(key)) return Fail<FeatureDto>("subscription.validation", "Feature key is required.");
        var row = await _db.Features.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key.Trim().ToLowerInvariant(), ct);
        if (row is null) return Fail<FeatureDto>("subscription.not_found", "Feature was not found.", 404);
        return SubscriptionResult<FeatureDto>.Success(await ToFeatureDtoWithUsageAsync(row, ct));
    }

    /// <summary>
    /// Safe delete: a feature may be removed outright only while nothing
    /// references it — no plan version entitlement (drafts included: a
    /// draft referencing it is work in progress, not garbage) and no
    /// tenant subscription override. Subscription entitlements resolve
    /// through plan versions, so the plan check covers them. Refusal
    /// names the usage so the operator knows what to clear first.
    /// Deactivation remains the way to retire a feature that history
    /// still references.
    /// </summary>
    public async Task<SubscriptionResult<bool>> DeleteFeatureAsync(string key, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<bool>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (string.IsNullOrWhiteSpace(key)) return Fail<bool>("subscription.validation", "Feature key is required.");
        var row = await _db.Features.FirstOrDefaultAsync(x => x.Key == key.Trim().ToLowerInvariant(), ct);
        if (row is null) return Fail<bool>("subscription.not_found", "Feature was not found.", 404);
        var usage = await LoadFeatureUsageAsync(new[] { row.Key }, ct);
        var (planCount, plans, overrideCount) = usage[row.Key];
        if (planCount > 0 || overrideCount > 0)
        {
            var parts = new List<string>();
            if (planCount > 0)
                parts.Add($"{planCount} plan(s) ({string.Join(", ", plans.Select(x => x.Code))}{(planCount > plans.Count ? ", …" : "")})");
            if (overrideCount > 0)
                parts.Add($"{overrideCount} tenant override(s)");
            return Fail<bool>("subscription.feature_in_use",
                $"Feature '{row.Key}' is used by {string.Join(" and ", parts)} and cannot be deleted. Remove it from those plans/overrides first, or deactivate it instead.", 409);
        }
        _db.Features.Remove(row);
        await AddAuditAsync(null, "feature.deleted", "feature", Guid.Empty, row.Key, ct);
        await _db.SaveChangesAsync(ct);
        NotifyFeatureEntitlementChanged(row.Key);
        return SubscriptionResult<bool>.Success(true);
    }

    // Usage for a set of feature keys in TWO queries total (never per-row):
    // distinct (feature, plan) pairs across every plan version, and
    // override counts grouped by key. Plan names are bounded to the first
    // 10 by code; the count is the true distinct-plan total.
    private async Task<Dictionary<string, (int PlanCount, IReadOnlyList<FeaturePlanUsageDto> Plans, int OverrideCount)>>
        LoadFeatureUsageAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var result = keys.ToDictionary(k => k,
            _ => (0, (IReadOnlyList<FeaturePlanUsageDto>)Array.Empty<FeaturePlanUsageDto>(), 0),
            StringComparer.Ordinal);
        if (keys.Count == 0) return result;
        var planRows = await _db.PlanEntitlements.AsNoTracking()
            .Where(x => keys.Contains(x.FeatureKey))
            .Select(x => new { x.FeatureKey, x.PlanVersion.PlanId, x.PlanVersion.Plan.Code, x.PlanVersion.Plan.Name })
            .Distinct().ToListAsync(ct);
        var overrideRows = await _db.Overrides.AsNoTracking()
            .Where(x => keys.Contains(x.FeatureKey))
            .GroupBy(x => x.FeatureKey)
            .Select(g => new { Key = g.Key, Count = g.Count() }).ToListAsync(ct);
        foreach (var group in planRows.GroupBy(x => x.FeatureKey))
        {
            var plans = group.OrderBy(x => x.Code, StringComparer.Ordinal)
                .Select(x => new FeaturePlanUsageDto(x.PlanId, x.Code, x.Name)).ToList();
            result[group.Key] = (plans.Count, plans.Take(10).ToList(), result[group.Key].Item3);
        }
        foreach (var row in overrideRows)
            result[row.Key] = (result[row.Key].Item1, result[row.Key].Item2, row.Count);
        return result;
    }

    private async Task<FeatureDto> ToFeatureDtoWithUsageAsync(SubscriptionFeature row, CancellationToken ct)
    {
        var usage = await LoadFeatureUsageAsync(new[] { row.Key }, ct);
        var (planCount, plans, overrideCount) = usage[row.Key];
        return ToFeatureDto(row) with
        {
            PlanUsageCount = planCount, PlanUsage = plans,
            OverrideUsageCount = overrideCount, IsKnownKey = KnownEntitlementKeys.IsKnown(row.Key)
        };
    }
}
