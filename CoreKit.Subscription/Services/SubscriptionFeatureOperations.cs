using CoreKit.Subscription.Contracts;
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
        if (string.IsNullOrWhiteSpace(key)) return Fail<FeatureDto>("subscription.validation", "Feature key is required.");
        var row = await _db.Features.FirstOrDefaultAsync(x => x.Key == key.Trim().ToLowerInvariant(), ct);
        if (row is null) return Fail<FeatureDto>("subscription.not_found", "Feature was not found.", 404);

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
        return SubscriptionResult<FeatureDto>.Success(ToFeatureDto(row));
    }
}
