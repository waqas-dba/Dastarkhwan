using CoreKit.Access.Contracts;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Notifications.Contracts;
using CoreKit.Notifications.Domain;
using CoreKit.Notifications.Persistence;
using CoreKit.Notifications.Push;
using CoreKit.Subscription.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Notifications.Services;

/// <summary>
/// THE one eligibility rule (Lane D F-07): fan-out proposes
/// candidate deliveries; this rule decides at EVERY send attempt —
/// config AND flag AND entitlement AND preference AND permission
/// (permission lives in RecipientResolver; the rest lives here).
/// A kill switch thrown, a plan expiring, a toggle flipped or a
/// permission revoked after fan-out therefore suppresses queued
/// retries, with the reason audited on the delivery row.
///
/// Owner rulings encoded exactly:
/// - Entitlement notifications.push_alerts gates ALL business
///   categories (orders, billing, security) at send time,
///   fail-closed unset. Registration is never gated.
/// - Flag notifications.push_delivery gates ALL categories
///   including security. Tenant plane evaluates per tenant;
///   platform plane evaluates against the fixed platform scope id
///   (the evaluator is tenant-keyed): kill switch / Disabled /
///   Retired / environment legs bind the platform plane, Released
///   with default-on enables it, Preview (assigned businesses)
///   does not include it.
/// - Platform_ops: no entitlement leg (no tenant plan), flag/config
///   only.
/// - Security preference is mandatory (no stored row, never off),
///   but entitlement + flag still gate its delivery.
/// </summary>
public sealed class PushEligibility
{
    public const string FlagKey = KnownFeatureFlags.NotificationsPushDelivery;
    public const string EntitlementKey = KnownEntitlementKeys.NotificationsPushAlerts;

    private readonly NotificationsDbContext _db;
    private readonly PushOptions _options;
    private readonly IFeatureFlagEvaluator? _flags;
    private readonly ISubscriptionEntitlementReader? _entitlements;

    public PushEligibility(NotificationsDbContext db, PushOptions options,
        IFeatureFlagEvaluator? flags = null,
        ISubscriptionEntitlementReader? entitlements = null)
    {
        _db = db;
        _options = options;
        _flags = flags;
        _entitlements = entitlements;
    }

    public bool IsConfigured => _options.IsConfigured;

    public async Task<bool> IsFlagEnabledAsync(string scope, Guid tenantId, CancellationToken ct = default)
    {
        if (_flags is null) return false;
        try
        {
            var evaluationTenant = scope == NotificationScopes.Platform
                ? AccessScope.PlatformId
                : tenantId;
            return await _flags.IsEnabledAsync(FlagKey, evaluationTenant, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Platform plane: true by definition (no plan). Tenant
    /// plane: the narrow Notifications entitlement leg — the plan
    /// VALUE of notifications.push_alerts on the current episode,
    /// read even when that episode is Expired/Suspended/past grace
    /// so the lapse alert itself can send when the value is ON
    /// (owner ruling); unset/off/cancelled/no plan fail closed.
    /// Absent reader or any failure answers false.</summary>
    public async Task<bool> IsEntitledAsync(string scope, Guid tenantId, CancellationToken ct = default)
    {
        if (scope == NotificationScopes.Platform) return true;
        if (_entitlements is null) return false;
        try
        {
            return await _entitlements.HasFeatureForNotificationsAsync(tenantId, EntitlementKey, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Stored preference or the permission-derived default
    /// (on). Security is always on. Caller must already know the
    /// category is eligible for the user; an ineligible category
    /// simply has no row and this answers the default, so fan-out
    /// permission checks remain the audience authority.</summary>
    public async Task<bool> IsPreferenceEnabledAsync(
        string scope, Guid tenantId, Guid userId, string category, CancellationToken ct = default)
    {
        if (category == NotificationCategories.Security) return true;
        var row = await _db.Preferences.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Scope == scope && x.TenantId == tenantId
                && x.UserId == userId && x.Category == category, ct);
        return row?.Enabled ?? true;
    }

    /// <summary>Gate legs in suppression-reason order. Returns null
    /// when every leg passes. Preference is skippable for the test
    /// alert only (it proves the device path); every other leg
    /// binds the test exactly like a real send.</summary>
    public async Task<string?> SuppressionReasonAsync(
        string scope, Guid tenantId, Guid userId, string category,
        bool checkPreference = true, CancellationToken ct = default)
    {
        if (!IsConfigured) return SuppressionReasons.NotConfigured;
        if (!await IsFlagEnabledAsync(scope, tenantId, ct))
            return SuppressionReasons.FlagDisabled;
        if (category != NotificationCategories.PlatformOps
            && !await IsEntitledAsync(scope, tenantId, ct))
            return SuppressionReasons.NotEntitled;
        if (checkPreference
            && !await IsPreferenceEnabledAsync(scope, tenantId, userId, category, ct))
            return SuppressionReasons.PreferenceOff;
        return null;
    }
}
