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
            .OrderByDescending(x => x.Status == SubscriptionStatus.Active || x.Status == SubscriptionStatus.Trialing ? 1 : 0)
            .ThenByDescending(x => x.StartsAtUtc)
            .FirstOrDefaultAsync(ct);
        if (subscription is null || !IsEntitled(subscription, time.GetUtcNow().UtcDateTime))
            return new EffectiveEntitlementDto(key, EntitlementType.Boolean, false, false, false, null);

        // Plain single-table lookups only (D-036). D-031 originally projected the feature,
        // plan entitlement and override in ONE combined query via correlated FirstOrDefault()
        // subqueries inside a Select; EF Core translates that shape with APPLY/LATERAL,
        // which the SQLite provider cannot do — the executed suite at c62c274 failed six
        // entitlement tests on exactly that translation, and provider-dependent SQL in a
        // core read path is the wrong trade for saving two round trips. Each lookup below
        // is a single-row indexed query on one table, translatable on every provider.
        // The cost is four small round trips on a cold path (feature checks are not yet
        // called per request); request-scoped memoization is the recorded future
        // optimization if a hot caller appears. Semantics are unchanged: a missing or
        // inactive feature yields the default DTO, an override wins over the plan
        // entitlement, and neither configured yields the unconfigured DTO carrying the
        // feature's type.
        var featureType = await db.Features.AsNoTracking()
            .Where(x => x.Key == key && x.Active)
            .Select(x => (EntitlementType?)x.Type)
            .FirstOrDefaultAsync(ct);
        if (featureType is null) return new EffectiveEntitlementDto(key, EntitlementType.Boolean, false, false, false, null);
        var plan = await db.PlanEntitlements.AsNoTracking()
            .Where(p => p.PlanVersionId == subscription.PlanVersionId && p.FeatureKey == key)
            .Select(p => new { p.Unlimited, p.BooleanValue, p.NumericValue })
            .FirstOrDefaultAsync(ct);
        var over = await db.Overrides.AsNoTracking()
            .Where(o => o.SubscriptionId == subscription.Id && o.FeatureKey == key)
            .Select(o => new { o.Unlimited, o.BooleanValue, o.NumericValue })
            .FirstOrDefaultAsync(ct);
        if (over is not null)
            return new EffectiveEntitlementDto(key, featureType.Value, true, over.Unlimited, over.BooleanValue, over.NumericValue, EntitlementSources.Override);
        if (plan is not null)
            return new EffectiveEntitlementDto(key, featureType.Value, true, plan.Unlimited, plan.BooleanValue, plan.NumericValue, EntitlementSources.Plan);
        return new EffectiveEntitlementDto(key, featureType.Value, false, false, null, null);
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
                x.GracePeriodDays, x.GraceExtensionDays, x.CancelAtUtc
            }).FirstOrDefaultAsync(ct);
        if (row is null) return null;
        if (row.StartsAtUtc > now) return SubscriptionStatus.Pending;
        if (row.CancelAtUtc is { } cancelAt && cancelAt <= now) return SubscriptionStatus.Cancelled;
        if (row.Status == SubscriptionStatus.PastDue)
            return row.GraceEndsAtUtc > now ? SubscriptionStatus.PastDue : SubscriptionStatus.Expired;
        // BL-4 (D-066): the not-yet-swept window computes the grace end from the
        // plan's grace days, so it must add the banked platform extension
        // (D-041) exactly as the lifecycle does when it stamps GraceEndsAtUtc —
        // otherwise an extended tenant reads Expired (and unentitled, see
        // IsEntitled) for the length of the extension until the sweep runs.
        // PastDue rows are NOT adjusted here: their stored GraceEndsAtUtc
        // already includes the extension.
        if (row.Status == SubscriptionStatus.Trialing && row.TrialEndsAtUtc is { } trialEnd && trialEnd <= now)
            return row.TrialEndsAtUtc!.Value.AddDays(row.GracePeriodDays + row.GraceExtensionDays) > now
                ? SubscriptionStatus.PastDue : SubscriptionStatus.Expired;
        if (row.Status == SubscriptionStatus.Active && row.CurrentPeriodEndsAtUtc is { } periodEnd && periodEnd <= now)
            return row.CurrentPeriodEndsAtUtc!.Value.AddDays(row.GracePeriodDays + row.GraceExtensionDays) > now
                ? SubscriptionStatus.PastDue : SubscriptionStatus.Expired;
        return row.Status;
    }

    private static bool IsEntitled(TenantSubscription row, DateTime now)
    {
        if (row.StartsAtUtc > now || row.CancelAtUtc is { } cancelAt && cancelAt <= now) return false;
        // BL-4 (D-066): for Active/Trialing rows the grace end is COMPUTED here
        // (the row is not yet PastDue, so no stored GraceEndsAtUtc exists), and
        // the computation includes the banked GraceExtensionDays (D-041) — the
        // lifecycle adds the same total when it stamps GraceEndsAtUtc on
        // entering PastDue, so the two readings agree across the sweep. The
        // PastDue leg below reads the stored value, which already includes the
        // extension; it is deliberately not extended again.
        return row.Status == SubscriptionStatus.Active && (row.CurrentPeriodEndsAtUtc > now
                || row.CurrentPeriodEndsAtUtc is { } activeEnd && row.GracePeriodDays + row.GraceExtensionDays > 0
                    && activeEnd.AddDays(row.GracePeriodDays + row.GraceExtensionDays) > now)
            || row.Status == SubscriptionStatus.Trialing && (row.TrialEndsAtUtc > now
                || row.TrialEndsAtUtc is { } trialEnd && row.GracePeriodDays + row.GraceExtensionDays > 0
                    && trialEnd.AddDays(row.GracePeriodDays + row.GraceExtensionDays) > now)
            || row.Status == SubscriptionStatus.PastDue && row.GraceEndsAtUtc > now;
    }
}
