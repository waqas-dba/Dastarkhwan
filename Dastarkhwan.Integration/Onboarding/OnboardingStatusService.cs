using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Entities;

namespace Dastarkhwan.Integration.Onboarding;

/// <summary>The status read's outcome: the status, or a tenant-selection
/// refusal. A requested tenant the caller is not an active member of is
/// indistinguishable from one that does not exist (no oracle).</summary>
public sealed record OnboardingStatusOutcome(OnboardingStatus? Status, bool TenantNotFound)
{
    public static OnboardingStatusOutcome Found(OnboardingStatus status) => new(status, false);
    public static OnboardingStatusOutcome NoTenant() => new(null, true);
    public static OnboardingStatusOutcome Unauthenticated() => new(null, false);
}

public interface IOnboardingStatusService
{
    /// <summary>Null status (and no tenant refusal) when the caller is not
    /// an authenticated, active user. <paramref name="tenantId"/> selects
    /// which of the caller's businesses readiness describes; it is
    /// validated against the caller's active memberships, never trusted.
    /// Without it, the preferred tenant is used.</summary>
    Task<OnboardingStatusOutcome> GetAsync(Guid? tenantId = null, CancellationToken ct = default);
}

/// <summary>
/// Reads the caller's state from the database through public Identity and
/// Tenant contracts, never from JWT claims, so a stale token cannot skip
/// a stage. OB-03: also composes the derived readiness verdict from the
/// Store / Subscription / Catalog summary reads — fresh per request, no
/// persisted progress, permission-shaped (billing detail only behind
/// subscription.view; branch-scoped callers see only their branches).
/// The module readers are optional so a composition without them answers
/// the legacy shape (readiness null) instead of failing; production
/// wiring registers all three.
/// </summary>
public sealed class OnboardingStatusService : IOnboardingStatusService
{
    private readonly IAuthService _auth;
    private readonly ITenantMembershipQuery _memberships;
    private readonly ITenantInfoProvider _tenants;
    private readonly IRlsSystemScope? _rls;
    private readonly IStoreReadinessReader? _storeReadiness;
    private readonly ISubscriptionStateReader? _subscriptionState;
    private readonly ICatalogMenuSummaryReader? _menuSummary;
    private readonly IAccessService? _access;
    private readonly TimeProvider _time;

    public OnboardingStatusService(
        IAuthService auth, ITenantMembershipQuery memberships, ITenantInfoProvider tenants,
        IRlsSystemScope? rls = null,
        IStoreReadinessReader? storeReadiness = null,
        ISubscriptionStateReader? subscriptionState = null,
        ICatalogMenuSummaryReader? menuSummary = null,
        IAccessService? access = null,
        TimeProvider? time = null)
    {
        _auth = auth;
        _memberships = memberships;
        _tenants = tenants;
        // Optional, the IRlsSystemScope pattern: null (and a no-op) while RLS
        // is disabled, so the service constructs and runs identically.
        _rls = rls;
        _storeReadiness = storeReadiness;
        _subscriptionState = subscriptionState;
        _menuSummary = menuSummary;
        _access = access;
        _time = time ?? TimeProvider.System;
    }

    public async Task<OnboardingStatusOutcome> GetAsync(
        Guid? tenantId = null, CancellationToken ct = default)
    {
        // RLS system scope (RLS plan §5): the status read lists the caller's
        // OWN memberships before any tenant scope exists for the request —
        // under the tenant_isolation policy those rows are invisible without
        // the system branch, so a user who already has a business would be
        // told forever that they still need to create one. Same treatment as
        // OnboardingBusinessService and TenantRoleReconciliation.
        using var _ = _rls?.EnterSystem();

        var current = await _auth.GetCurrentUserAsync(ct);
        if (current.IsFailure)
            return OnboardingStatusOutcome.Unauthenticated();

        var user = current.Value;
        if (!user.IsActive)
            return OnboardingStatusOutcome.Unauthenticated();

        if (!user.EmailConfirmed)
        {
            var verifyReadiness = ComposeReadiness(
                emailConfirmed: false, tenantId: null, tenantStatus: null,
                store: null, subscription: null, menu: null,
                shaping: new OnboardingReadinessShaping(true, false, null));
            return OnboardingStatusOutcome.Found(new OnboardingStatus(
                OnboardingStages.VerifyEmail, false, null,
                Array.Empty<OnboardingTenant>(), verifyReadiness));
        }

        var activeMemberships = (await _memberships.ListForUserAsync(user.Id, ct))
            .Where(m => m.IsActive)
            .ToList();

        var tenantIds = activeMemberships.Select(m => m.TenantId).Distinct().ToList();
        var infos = await _tenants.GetByIdsAsync(tenantIds, ct);

        var tenants = new List<OnboardingTenant>();
        foreach (var membership in activeMemberships)
        {
            if (!infos.TryGetValue(membership.TenantId, out var info) || info.Status == TenantStatus.Archived)
                continue;

            tenants.Add(new OnboardingTenant(
                info.Id, info.Name, info.Status.ToString(), membership.IsOwner));
        }

        var preferred = tenants.Count == 0
            ? null
            : await _memberships.FindPreferredActiveTenantIdAsync(user.Id, ct);

        // Tenant selection: explicit id validated against ACTIVE
        // memberships (archived included — its readiness answers the
        // blocker truthfully instead of pretending the business is gone);
        // a non-member id refuses exactly like a missing one.
        Guid? selectedTenantId;
        if (tenantId is { } requested)
        {
            if (activeMemberships.All(m => m.TenantId != requested)
                || !infos.ContainsKey(requested))
                return OnboardingStatusOutcome.NoTenant();
            selectedTenantId = requested;
        }
        else
        {
            selectedTenantId = preferred ?? tenants.FirstOrDefault()?.Id;
        }

        OnboardingReadiness? readiness = null;
        if (_storeReadiness is not null && _subscriptionState is not null && _menuSummary is not null)
        {
            if (selectedTenantId is { } selected
                && infos.TryGetValue(selected, out var selectedInfo))
            {
                var membership = activeMemberships.First(m => m.TenantId == selected);
                var shaping = await ShapingAsync(user.Id, selected, membership.IsOwner, ct);
                var store = await _storeReadiness.GetReadinessAsync(
                    selected, _time.GetUtcNow().UtcDateTime, ct);
                var subscription = await _subscriptionState.GetStateSummaryAsync(selected, ct);
                var menu = await _menuSummary.GetMenuSummaryAsync(selected, ct);
                readiness = ComposeReadiness(
                    emailConfirmed: true, selected, selectedInfo.Status.ToString(),
                    store, subscription, menu, shaping);
            }
            else
            {
                readiness = ComposeReadiness(
                    emailConfirmed: true, tenantId: null, tenantStatus: null,
                    store: null, subscription: null, menu: null,
                    shaping: new OnboardingReadinessShaping(true, false, null));
            }
        }

        return OnboardingStatusOutcome.Found(new OnboardingStatus(
            tenants.Count == 0 ? OnboardingStages.CreateBusiness : OnboardingStages.Ready,
            true,
            preferred,
            tenants,
            readiness));
    }

    private static OnboardingReadiness ComposeReadiness(
        bool emailConfirmed, Guid? tenantId, string? tenantStatus,
        StoreReadinessDto? store, SubscriptionStateSummaryDto? subscription,
        CatalogMenuSummaryDto? menu, OnboardingReadinessShaping shaping)
        => OnboardingReadinessComposer.Compose(new OnboardingReadinessFacts(
            emailConfirmed, tenantId, tenantStatus, store, subscription, menu, shaping));

    /// <summary>
    /// Permission shaping for the SELECTED tenant (explicit-scope access
    /// read — the token's ambient tenant may differ or be absent, and
    /// must never shape another business's answer). Owners see the whole
    /// picture; tenant store.view holders likewise. Everyone else is
    /// branch-partial over the branches where they hold store.view.
    /// Billing detail needs subscription.view. Without an access service
    /// wired, non-owners fail closed to branch-partial/no-billing.
    /// </summary>
    private async Task<OnboardingReadinessShaping> ShapingAsync(
        Guid userId, Guid tenantId, bool isOwner, CancellationToken ct)
    {
        if (isOwner)
            return new OnboardingReadinessShaping(true, true, null);
        if (_access is null)
            return new OnboardingReadinessShaping(false, false, new HashSet<Guid>());

        var access = await _access.GetAccessAsync(userId, AccessScope.ForTenant(tenantId), ct);
        var canViewBilling = access.Has(SubscriptionPermissionNames.View);
        if (access.IsOwner || access.Has(StorePermissionNames.View))
            return new OnboardingReadinessShaping(true, canViewBilling || access.IsOwner, null);

        var branchAccess = await _access.GetBranchAccessAsync(userId, ct);
        var authorized = branchAccess
            .Where(b => b.Permissions.Contains(StorePermissionNames.View))
            .Select(b => b.BranchId)
            .ToHashSet();
        return new OnboardingReadinessShaping(false, canViewBilling, authorized);
    }
}
