using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

public sealed class SubscriptionEntitlementReader(SubscriptionDbContext db, TimeProvider time) : ISubscriptionEntitlementReader
{
    public async Task<EffectiveEntitlementDto> GetEntitlementAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        var key = featureKey.Trim().ToLowerInvariant();
        // Platform/system operation: cross-tenant by design (permission-guarded).
        // This reader is called with an explicit tenant id by server-side consumers whose
        // ambient tenant may differ or be absent; isolation is enforced by the caller's
        // tenant context, and the explicit TenantId predicate below scopes the read.
        var subscription = await db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status != SubscriptionStatus.Cancelled && x.Status != SubscriptionStatus.Expired && x.Status != SubscriptionStatus.Suspended)
            .OrderByDescending(x => x.StartsAtUtc).FirstOrDefaultAsync(ct);
        if (subscription is null || !IsEntitled(subscription, time.GetUtcNow().UtcDateTime))
            return new EffectiveEntitlementDto(key, EntitlementType.Boolean, false, false, false, null);

        // One combined query for everything else (D-031): the feature's type plus the
        // plan-entitlement and override values for this subscription, projected together
        // so a feature check costs two round trips in total instead of four sequential
        // ones. Semantics are unchanged: a missing/inactive feature yields the default
        // DTO, an override wins over the plan entitlement, and neither configured yields
        // the unconfigured DTO carrying the feature's type.
        var row = await db.Features.AsNoTracking()
            .Where(x => x.Key == key && x.Active)
            .Select(f => new
            {
                f.Type,
                Plan = db.PlanEntitlements
                    .Where(p => p.PlanVersionId == subscription.PlanVersionId && p.FeatureKey == key)
                    .Select(p => new { p.Unlimited, p.BooleanValue, p.NumericValue })
                    .FirstOrDefault(),
                Over = db.Overrides
                    .Where(o => o.SubscriptionId == subscription.Id && o.FeatureKey == key)
                    .Select(o => new { o.Unlimited, o.BooleanValue, o.NumericValue })
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync(ct);
        if (row is null) return new EffectiveEntitlementDto(key, EntitlementType.Boolean, false, false, false, null);
        if (row.Over is not null)
            return new EffectiveEntitlementDto(key, row.Type, true, row.Over.Unlimited, row.Over.BooleanValue, row.Over.NumericValue);
        if (row.Plan is not null)
            return new EffectiveEntitlementDto(key, row.Type, true, row.Plan.Unlimited, row.Plan.BooleanValue, row.Plan.NumericValue);
        return new EffectiveEntitlementDto(key, row.Type, false, false, null, null);
    }

    public async Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        var entitlement = await GetEntitlementAsync(tenantId, featureKey, ct);
        return entitlement.Configured && (entitlement.Type == EntitlementType.Boolean
            ? entitlement.BooleanValue == true
            : entitlement.Unlimited || entitlement.NumericValue > 0m);
    }

    public async Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        var entitlement = await GetEntitlementAsync(tenantId, featureKey, ct);
        return entitlement.Configured && entitlement.Type == EntitlementType.Numeric && !entitlement.Unlimited
            ? entitlement.NumericValue
            : null;
    }

    public async Task<bool> IsWithinLimitAsync(Guid tenantId, string featureKey, decimal currentUsage, CancellationToken ct = default)
    {
        if (currentUsage < 0) return false;
        var entitlement = await GetEntitlementAsync(tenantId, featureKey, ct);
        if (!entitlement.Configured || entitlement.Type != EntitlementType.Numeric) return false;
        return entitlement.Unlimited || entitlement.NumericValue is { } limit && currentUsage < limit;
    }

    public async Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
    {
        var now = time.GetUtcNow().UtcDateTime;
        // Platform/system operation: cross-tenant by design (permission-guarded).
        var row = await db.Subscriptions.IgnoreQueryFilters().AsNoTracking().Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.StartsAtUtc).Select(x => new
            {
                x.Status, x.StartsAtUtc, x.GraceEndsAtUtc, x.CurrentPeriodEndsAtUtc, x.TrialEndsAtUtc,
                x.GracePeriodDays, x.CancelAtUtc
            }).FirstOrDefaultAsync(ct);
        if (row is null) return null;
        if (row.StartsAtUtc > now) return SubscriptionStatus.Pending;
        if (row.CancelAtUtc is { } cancelAt && cancelAt <= now) return SubscriptionStatus.Cancelled;
        if (row.Status == SubscriptionStatus.PastDue)
            return row.GraceEndsAtUtc > now ? SubscriptionStatus.PastDue : SubscriptionStatus.Expired;
        if (row.Status == SubscriptionStatus.Trialing && row.TrialEndsAtUtc is { } trialEnd && trialEnd <= now)
            return row.TrialEndsAtUtc!.Value.AddDays(row.GracePeriodDays) > now
                ? SubscriptionStatus.PastDue : SubscriptionStatus.Expired;
        if (row.Status == SubscriptionStatus.Active && row.CurrentPeriodEndsAtUtc is { } periodEnd && periodEnd <= now)
            return row.CurrentPeriodEndsAtUtc!.Value.AddDays(row.GracePeriodDays) > now
                ? SubscriptionStatus.PastDue : SubscriptionStatus.Expired;
        return row.Status;
    }

    private static bool IsEntitled(TenantSubscription row, DateTime now)
    {
        if (row.StartsAtUtc > now || row.CancelAtUtc is { } cancelAt && cancelAt <= now) return false;
        return row.Status == SubscriptionStatus.Active && (row.CurrentPeriodEndsAtUtc > now
                || row.CurrentPeriodEndsAtUtc is { } activeEnd && row.GracePeriodDays > 0
                    && activeEnd.AddDays(row.GracePeriodDays) > now)
            || row.Status == SubscriptionStatus.Trialing && (row.TrialEndsAtUtc > now
                || row.TrialEndsAtUtc is { } trialEnd && row.GracePeriodDays > 0
                    && trialEnd.AddDays(row.GracePeriodDays) > now)
            || row.Status == SubscriptionStatus.PastDue && row.GraceEndsAtUtc > now;
    }
}
