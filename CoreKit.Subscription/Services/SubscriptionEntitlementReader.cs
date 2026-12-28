using CoreKit.Access.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

public sealed class SubscriptionEntitlementReader(SubscriptionDbContext db, TimeProvider time,
    IRlsSystemScope? rls = null) : ISubscriptionEntitlementReader, ISubscriptionStateReader
{
    /// <summary>
    /// OB-02: the tenant's subscription state in one explicit-tenant read.
    /// Episode selection mirrors the module's own "current" definition
    /// (Pending/Trialing/Active/PastDue/Suspended, newest first); when no
    /// current episode exists the newest past episode still answers, so an
    /// expired/cancelled tenant reads expired/cancelled — never "none",
    /// which is reserved for a tenant that never had a subscription.
    /// Effective status and the entitled verdict reuse the exact
    /// computations the summary DTO and operations-entitled gate use
    /// (SubscriptionService.EffectiveStatusOf), so readiness can never
    /// call a tenant entitled while feature gates refuse. Billing flags
    /// are scoped to the selected episode's invoices.
    /// </summary>
    public async Task<SubscriptionStateSummaryDto> GetStateSummaryAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        // ENT (WhatsApp RLS-scope 404): explicit-tenant read — enter
        // THAT tenant's RLS scope, or an anonymous caller (public
        // WhatsApp handoff) reads zero rows under RLS and every
        // entitled store answers the generic 404. Narrowing only;
        // disposed with the read.
        using var tenantScope = rls?.EnterTenant(tenantId);
        var now = time.GetUtcNow().UtcDateTime;
        // Platform/system operation: cross-tenant by design, explicit
        // TenantId predicate scopes the read (the reader precedent above).
        var row = await db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.Status == SubscriptionStatus.Pending
                || x.Status == SubscriptionStatus.Trialing
                || x.Status == SubscriptionStatus.Active
                || x.Status == SubscriptionStatus.PastDue
                || x.Status == SubscriptionStatus.Suspended ? 1 : 0)
            .ThenByDescending(x => x.StartsAtUtc)
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return new SubscriptionStateSummaryDto(
                SubscriptionStates.None, false, null, false, false);

        // BILL-07 (§8.2/§8.4): billing flags describe the SUBSCRIPTION
        // episode — an outstanding/pending commission bill never makes
        // the subscription read unpaid or pending-review, and overdue
        // commission has no entitlement consequence.
        var invoiceOutstanding = await db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId && x.SubscriptionId == row.Id
                && (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue)
                && x.Total > x.Paid
                // BILL-08 P1-3: subscription-purpose set membership.
                && InvoicePurposes.SubscriptionPurposes.Contains(x.Purpose), ct);
        var paymentPendingReview = await db.Payments.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId
                && x.Status == ManualPaymentStatus.PendingReview
                && db.Invoices.IgnoreQueryFilters()
                    .Any(i => i.Id == x.InvoiceId && i.SubscriptionId == row.Id
                        && InvoicePurposes.SubscriptionPurposes.Contains(i.Purpose)), ct);

        var effective = SubscriptionService.EffectiveStatusOf(row, now);
        // The operations-entitled formula verbatim: PastDue is entitled
        // only inside grace, which EffectiveStatusOf already encodes by
        // mapping past-grace rows to Expired.
        var entitled = effective is SubscriptionStatus.Active or SubscriptionStatus.Trialing
                or SubscriptionStatus.PastDue
            && row.PendingChangeKind != PendingChangeKinds.Upgrade
            && row.StartsAtUtc <= now && (row.CancelAtUtc is null || row.CancelAtUtc > now);
        var state = effective switch
        {
            SubscriptionStatus.Pending => paymentPendingReview
                ? SubscriptionStates.PendingReview
                : SubscriptionStates.PendingPayment,
            SubscriptionStatus.Trialing => SubscriptionStates.Trialing,
            SubscriptionStatus.Active => SubscriptionStates.Active,
            SubscriptionStatus.PastDue => SubscriptionStates.PastDueGrace,
            SubscriptionStatus.Suspended => SubscriptionStates.Suspended,
            SubscriptionStatus.Cancelled => SubscriptionStates.Cancelled,
            _ => SubscriptionStates.Expired,
        };
        return new SubscriptionStateSummaryDto(
            state, entitled, effective, invoiceOutstanding, paymentPendingReview);
    }

    public async Task<EffectiveEntitlementDto> GetEntitlementAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        // ENT (WhatsApp RLS-scope 404): explicit-tenant read — enter
        // THAT tenant's RLS scope, or an anonymous caller (public
        // WhatsApp handoff) reads zero rows under RLS and every
        // entitled store answers the generic 404. Narrowing only;
        // disposed with the read.
        using var tenantScope = rls?.EnterTenant(tenantId);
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
            return WithDisplay(new EffectiveEntitlementDto(key, EntitlementType.Boolean, false, false, false, null), null, null);
        // MVP-04: stamp the time bound on every entitled answer so
        // caching consumers expire with the subscription, not after it.
        var validUntil = EntitlementValidUntilUtc(subscription);
        return await LookupValueAsync(subscription, key, validUntil, ct);
    }

    /// <summary>The configured VALUE on one episode (feature catalogue
    /// row, then override-wins-over-plan), with no episode-status or
    /// time leg of its own — callers decide which episodes may answer.
    /// Shared verbatim by the general reader and the narrow
    /// Notifications leg so precedence can never drift between them.</summary>
    private async Task<EffectiveEntitlementDto> LookupValueAsync(
        TenantSubscription subscription, string key, DateTime? validUntil, CancellationToken ct)
    {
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
        var feature = await db.Features.AsNoTracking()
            .Where(x => x.Key == key && x.Active)
            .Select(x => new { x.Type, x.Name, x.Unit })
            .FirstOrDefaultAsync(ct);
        if (feature is null)
            return WithDisplay(new EffectiveEntitlementDto(key, EntitlementType.Boolean, false, false, false, null, ValidUntilUtc: validUntil), null, null);
        var featureType = (EntitlementType?)feature.Type;
        var plan = await db.PlanEntitlements.AsNoTracking()
            .Where(p => p.PlanVersionId == subscription.PlanVersionId && p.FeatureKey == key)
            .Select(p => new { p.Unlimited, p.BooleanValue, p.NumericValue })
            .FirstOrDefaultAsync(ct);
        var over = await db.Overrides.AsNoTracking()
            .Where(o => o.SubscriptionId == subscription.Id && o.FeatureKey == key)
            .Select(o => new { o.Unlimited, o.BooleanValue, o.NumericValue })
            .FirstOrDefaultAsync(ct);
        if (over is not null)
            return WithDisplay(new EffectiveEntitlementDto(key, featureType.Value, true, over.Unlimited, over.BooleanValue, over.NumericValue, EntitlementSources.Override, ValidUntilUtc: validUntil), feature.Name, feature.Unit);
        if (plan is not null)
            return WithDisplay(new EffectiveEntitlementDto(key, featureType.Value, true, plan.Unlimited, plan.BooleanValue, plan.NumericValue, EntitlementSources.Plan, ValidUntilUtc: validUntil), feature.Name, feature.Unit);
        return WithDisplay(new EffectiveEntitlementDto(key, featureType.Value, false, false, null, null, ValidUntilUtc: validUntil), feature.Name, feature.Unit);
    }

    /// <summary>OB-10: plain display name + unit on the effective
    /// entitlement — catalogue words when real, registry words when the
    /// catalogue name is blank or the raw key.</summary>
    private static EffectiveEntitlementDto WithDisplay(
        EffectiveEntitlementDto value, string? catalogueName, string? catalogueUnit)
    {
        KnownEntitlementKeys.TryGet(value.FeatureKey, out var known);
        var name = !string.IsNullOrWhiteSpace(catalogueName)
                && !string.Equals(catalogueName.Trim(), value.FeatureKey, StringComparison.OrdinalIgnoreCase)
            ? catalogueName.Trim()
            : known?.Name;
        var unit = !string.IsNullOrWhiteSpace(catalogueUnit) ? catalogueUnit.Trim() : known?.Unit;
        return value with { DisplayName = name, Unit = unit };
    }

    public async Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        var entitlement = await GetEntitlementAsync(tenantId, featureKey, ct);
        return IsGranted(entitlement);
    }

    private static bool IsGranted(EffectiveEntitlementDto entitlement)
        => entitlement.Configured && (entitlement.Type == EntitlementType.Boolean
            ? entitlement.BooleanValue == true
            : entitlement.Unlimited || entitlement.NumericValue > 0m);

    /// <summary>Notifications-only plan-value leg (contract doc on
    /// ISubscriptionEntitlementReader.HasFeatureForNotificationsAsync):
    /// restricted INSIDE the reader to notifications.push_alerts —
    /// any other key answers false here however it is configured, so
    /// this leg can never become a general lapsed-episode reader.
    /// Episode selection keeps the general reader's "live episode
    /// first" order, then PastDue, Suspended, Pending, Expired — a
    /// future-dated Pending renewal therefore never shadows the live
    /// episode, and a restart's Pending episode outranks the lapsed
    /// one it replaces. But cancellation is time-first (P2-1): when
    /// the NEWEST episode overall is Cancelled, or its CancelAtUtc
    /// has already passed, the answer is false — an older Expired/
    /// Suspended episode with the value ON must not shadow the
    /// cancellation that superseded it. Future-dated non-Pending
    /// episodes are not current and never answer (nor veto). The
    /// value lookup itself is LookupValueAsync verbatim:
    /// unset/off/inactive-feature fail closed exactly like the
    /// general reader. No operational entitlement is granted here.
    /// D-175: this leg also bypasses the pending-upgrade
    /// restriction that binds the general reader — phone alerts
    /// (billing and security included) continue while an upgrade
    /// bill is unpaid/awaiting verification, provided the plan
    /// value is on. Deliberate: a shop that cannot trade until it
    /// pays must still be reachable about the payment and about
    /// account security.</summary>
    public async Task<bool> HasFeatureForNotificationsAsync(
        Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        var key = featureKey.Trim().ToLowerInvariant();
        if (!string.Equals(key, KnownEntitlementKeys.NotificationsPushAlerts,
                StringComparison.Ordinal))
            return false;
        using var tenantScope = rls?.EnterTenant(tenantId);
        var now = time.GetUtcNow().UtcDateTime;
        // Platform/system operation: cross-tenant by design, explicit
        // TenantId predicate scopes the read (the reader precedent).
        // P2-1: newest-episode cancellation veto, checked before the
        // status-ranked selection below (which ranks Cancelled last
        // and would let an older lapsed ON episode answer instead).
        var newest = await db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId
                && (x.Status == SubscriptionStatus.Pending || x.StartsAtUtc <= now))
            .OrderByDescending(x => x.StartsAtUtc)
            .Select(x => new { x.Status, x.CancelAtUtc })
            .FirstOrDefaultAsync(ct);
        if (newest is null
            || newest.Status == SubscriptionStatus.Cancelled
            || (newest.CancelAtUtc is { } newestCancelAt && newestCancelAt <= now))
            return false;
        var subscription = await db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId
                && (x.Status == SubscriptionStatus.Pending || x.StartsAtUtc <= now))
            .OrderByDescending(x => x.Status == SubscriptionStatus.Active
                || x.Status == SubscriptionStatus.Trialing ? 4
                : x.Status == SubscriptionStatus.PastDue ? 3
                : x.Status == SubscriptionStatus.Suspended ? 2
                : x.Status == SubscriptionStatus.Pending ? 1
                : x.Status == SubscriptionStatus.Expired ? 0
                : -1)
            .ThenByDescending(x => x.StartsAtUtc)
            .FirstOrDefaultAsync(ct);
        if (subscription is null
            || subscription.Status == SubscriptionStatus.Cancelled
            || (subscription.CancelAtUtc is { } cancelAt && cancelAt <= now))
            return false;
        var entitlement = await LookupValueAsync(subscription, key, validUntil: null, ct);
        return IsGranted(entitlement);
    }

    /// <summary>D-175 kitchen-board verdict with the
    /// values-before-enforcement cutover rule (contract doc on
    /// ISubscriptionEntitlementReader.GetKitchenBoardAccessAsync).
    /// The board is the ONLY surface this key gates: Orders-page
    /// Preparing/Ready and kitchen ticket printing are deliberately
    /// not gated, so a shop without the board can still cook.
    /// Legacy rule, measurable per shop: entitled episode whose
    /// pinned version carries NO explicit kitchen.display value
    /// (and no override) keeps the board until renewal or an
    /// override states a value — existing boards never switch off
    /// because a key was added to the registry. A missing feature
    /// catalogue row is the same pre-key state; an INACTIVE or
    /// mis-typed feature row is an explicit platform act and fails
    /// closed. Explicit override wins over the plan value.</summary>
    public async Task<KitchenBoardAccessDto> GetKitchenBoardAccessAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        using var tenantScope = rls?.EnterTenant(tenantId);
        var now = time.GetUtcNow().UtcDateTime;
        // Platform/system operation: cross-tenant by design, explicit
        // TenantId predicate scopes the read (the reader precedent).
        // Episode selection mirrors the state summary: current
        // episodes first, then newest — so a cancelled/expired
        // newest episode reads paused, never shadowed by history.
        var subscription = await db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.Status == SubscriptionStatus.Pending
                || x.Status == SubscriptionStatus.Trialing
                || x.Status == SubscriptionStatus.Active
                || x.Status == SubscriptionStatus.PastDue
                || x.Status == SubscriptionStatus.Suspended ? 1 : 0)
            .ThenByDescending(x => x.StartsAtUtc)
            .FirstOrDefaultAsync(ct);
        if (subscription is null || !IsEntitled(subscription, now))
            return new KitchenBoardAccessDto("paused");

        var feature = await db.Features.AsNoTracking()
            .Where(x => x.Key == KnownEntitlementKeys.KitchenDisplay)
            .Select(x => new { x.Active, x.Type })
            .FirstOrDefaultAsync(ct);
        if (feature is null)
            return new KitchenBoardAccessDto("legacy_included");
        if (!feature.Active || feature.Type != EntitlementType.Boolean)
            return new KitchenBoardAccessDto("not_included");

        var over = await db.Overrides.AsNoTracking()
            .Where(o => o.SubscriptionId == subscription.Id
                && o.FeatureKey == KnownEntitlementKeys.KitchenDisplay)
            .Select(o => new { o.BooleanValue })
            .FirstOrDefaultAsync(ct);
        if (over is not null)
            return new KitchenBoardAccessDto(
                over.BooleanValue == true ? "included" : "not_included");

        var plan = await db.PlanEntitlements.AsNoTracking()
            .Where(p => p.PlanVersionId == subscription.PlanVersionId
                && p.FeatureKey == KnownEntitlementKeys.KitchenDisplay)
            .Select(p => new { p.BooleanValue })
            .FirstOrDefaultAsync(ct);
        if (plan is null || plan.BooleanValue is null)
            return new KitchenBoardAccessDto("legacy_included");
        return new KitchenBoardAccessDto(
            plan.BooleanValue == true ? "included" : "not_included");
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
        // ENT (WhatsApp RLS-scope 404): explicit-tenant read — enter
        // THAT tenant's RLS scope, or an anonymous caller (public
        // WhatsApp handoff) reads zero rows under RLS and every
        // entitled store answers the generic 404. Narrowing only;
        // disposed with the read.
        using var tenantScope = rls?.EnterTenant(tenantId);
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

    /// <summary>MVP-04: when this row's entitlement ends on time alone —
    /// the same horizon IsEntitled evaluates (period/trial end plus
    /// grace + banked extension for unswept Active/Trialing rows; the
    /// stored grace end for PastDue), capped by a scheduled
    /// cancellation. Null only when the row carries no end at all.</summary>
    internal static DateTime? EntitlementValidUntilUtc(TenantSubscription row)
    {
        var graceDays = row.GracePeriodDays + row.GraceExtensionDays;
        DateTime? horizon = row.Status switch
        {
            SubscriptionStatus.Active => row.CurrentPeriodEndsAtUtc is { } periodEnd
                ? (graceDays > 0 ? periodEnd.AddDays(graceDays) : periodEnd)
                : null,
            SubscriptionStatus.Trialing => row.TrialEndsAtUtc is { } trialEnd
                ? (graceDays > 0 ? trialEnd.AddDays(graceDays) : trialEnd)
                : null,
            SubscriptionStatus.PastDue => row.GraceEndsAtUtc,
            _ => null,
        };
        if (row.CancelAtUtc is { } cancelAt && (horizon is null || cancelAt < horizon))
            horizon = cancelAt;
        return horizon;
    }

    private static bool IsEntitled(TenantSubscription row, DateTime now)
    {
        // D-175 upgrade restriction: while an upgrade bill is
        // unpaid/awaiting verification, normal subscription-
        // entitled operations are restricted. Account, billing
        // reads and payment submission do not pass through this
        // reader and stay available. Verified payment (or
        // cancelling the pending upgrade) clears the kind and
        // lifts the restriction.
        if (row.PendingChangeKind == PendingChangeKinds.Upgrade) return false;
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
