using CoreKit.Access.Contracts;
using CoreKit.Notifications.Contracts;
using CoreKit.Notifications.Domain;
using CoreKit.Tenant.Abstractions;

namespace CoreKit.Notifications.Services;

/// <summary>
/// Permission-keyed recipient resolution, composed from existing
/// contracts (Lane D F-09): Access assignment/role resolution via
/// IAccessService fresh access (which already applies membership,
/// membership-generation, scope-allowlist stripping and the
/// manage⇒view expansion), the Integration branch validator
/// (branch-in-tenant proof + Closed/Suspended), and the Tenant
/// membership reader (candidate enumeration). Access itself knows
/// no Store/Tenant rows; this composition is where the three facts
/// meet, and it re-derives none of their semantics.
///
/// Scope filter is mandatory: tenant kinds resolve only inside the
/// named tenant (a platform grant of subscription.view therefore
/// never receives tenant billing), platform kinds only inside the
/// platform scope. Branch rule mirrors inbox visibility: tenant-wide
/// grant OR exact-branch grant; Closed branches deny branch grants,
/// Suspended branches deny operational permissions. AllPermissions
/// kinds (CodFailed) match on the UNION of tenant-wide and
/// exact-branch permissions — orders.view tenant-wide plus
/// payments.confirm in the branch (or the reverse) is a recipient.
///
/// Suspended tenant (owner ruling): billing + security recipients
/// still resolve and members may register/status/preferences/test —
/// membership and permission legs use the narrow
/// allowing-suspended reads, which exist only for this path and
/// authorize nothing operational. Orders recipients do NOT resolve
/// while Suspended, and a queued order delivery rechecked after
/// suspension suppresses permission_revoked. Pending/Archived/
/// unknown tenants resolve nobody (fail closed).
/// </summary>
public sealed class RecipientResolver
{
    private readonly IAccessService? _access;
    private readonly ITenantMembershipReader? _members;
    private readonly IBranchScopeValidator? _branchValidator;
    private readonly INotificationsTenantStatusChecker? _tenantStatus;

    public RecipientResolver(IAccessService? access = null,
        ITenantMembershipReader? members = null,
        IBranchScopeValidator? branchValidator = null,
        INotificationsTenantStatusChecker? tenantStatus = null)
    {
        _access = access;
        _members = members;
        _branchValidator = branchValidator;
        _tenantStatus = tenantStatus;
    }

    // No memo: fan-out and dispatch share one worker scope, and a
    // tenant suspended between them must suppress queued orders in
    // the same pass. The bridge behind this port is cache-backed.
    private async Task<string?> TenantStatusAsync(Guid tenantId, CancellationToken ct)
    {
        if (_tenantStatus is null) return null;
        try { return await _tenantStatus.GetTenantStatusAsync(tenantId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    private static bool IsOpen(string? status) => status is "Active" or "Suspended";

    /// <summary>Orders buzz only for an Active tenant. Subject-only
    /// kinds (security, and the own-device test whose category is
    /// orders) are exempt — they are the suspended tenant's path.</summary>
    private static bool CategoryAllowedWhileSuspended(PushKindDefinition definition)
        => definition.SubjectOnly
           || definition.Category != NotificationCategories.Orders;

    /// <summary>All user ids eligible for one event under its kind
    /// rule, resolved fresh. Empty when a required contract is not
    /// composed (fail closed — no resolver, no buzz).</summary>
    public async Task<IReadOnlyList<Guid>> ResolveRecipientsAsync(
        PushKindDefinition definition, string scope, Guid tenantId, Guid? branchId,
        Guid? subjectUserId, CancellationToken ct = default)
    {
        if (_access is null) return Array.Empty<Guid>();

        if (definition.SubjectOnly)
        {
            if (subjectUserId is not { } subject) return Array.Empty<Guid>();
            return await IsMemberAsync(scope, tenantId, subject, ct)
                ? new[] { subject }
                : Array.Empty<Guid>();
        }

        if (scope == NotificationScopes.Platform)
        {
            var assignments = await _access.ListScopeAssignmentsAsync(
                AccessScope.ForPlatform(AccessScope.PlatformId), ct);
            var result = new List<Guid>();
            foreach (var userId in assignments.Select(a => a.UserId).Distinct())
            {
                var access = await _access.GetFreshAccessAsync(
                    userId, AccessScope.ForPlatform(AccessScope.PlatformId), ct);
                if (access.IsMember && Matches(definition, access.Permissions))
                    result.Add(userId);
            }
            return result;
        }

        if (_members is null) return Array.Empty<Guid>();
        var status = await TenantStatusAsync(tenantId, ct);
        if (!IsOpen(status)) return Array.Empty<Guid>();
        if (status == "Suspended" && !CategoryAllowedWhileSuspended(definition))
            return Array.Empty<Guid>();

        var recipients = new HashSet<Guid>();
        var tenantPermissions = new Dictionary<Guid, IReadOnlySet<string>>();

        // Tenant-wide leg: every current member (deactivated members
        // are excluded by the membership reader / fresh access). The
        // allowing-suspended legs keep billing/security resolving
        // for a Suspended tenant; for an Active tenant they answer
        // exactly like the ordinary reads.
        foreach (var (userId, _) in await _members.ListMembersAllowingSuspendedTenantAsync(tenantId, ct))
        {
            var access = await _access.GetFreshAccessAllowingSuspendedScopeAsync(
                userId, AccessScope.ForTenant(tenantId), ct);
            if (!access.IsMember) continue;
            tenantPermissions[userId] = access.Permissions;
            if (Matches(definition, access.Permissions))
                recipients.Add(userId);
        }

        // Exact-branch leg for branch-allowable permissions. Active
        // tenants only: branch grants are operational, and the only
        // branch-allowable kinds are orders kinds, which never
        // resolve while Suspended (gated above).
        if (status == "Active" && branchId is { } bid
            && definition.AnyPermissions.Concat(definition.AllPermissions)
                .All(AccessScopePolicy.IsBranchAllowable)
            && await IsBranchUsableAsync(tenantId, bid, ct))
        {
            var assignments = await _access.ListScopeAssignmentsAsync(
                AccessScope.ForBranch(bid), ct);
            foreach (var userId in assignments.Select(a => a.UserId).Distinct())
            {
                if (recipients.Contains(userId)) continue;
                // Branch membership itself requires current tenant
                // membership (provider), so a removed member's stale
                // branch assignment resolves to no access here.
                var branchAccess = await _access.GetFreshAccessAsync(
                    userId, AccessScope.ForBranch(bid), ct);
                if (!branchAccess.IsMember) continue;
                // Union across scopes: CodFailed's orders.view in one
                // scope and payments.confirm in the other still
                // counts — the person can do both jobs for this
                // branch's order.
                if (!tenantPermissions.TryGetValue(userId, out var tenantPerms))
                {
                    var tenantAccess = await _access.GetFreshAccessAllowingSuspendedScopeAsync(
                        userId, AccessScope.ForTenant(tenantId), ct);
                    tenantPerms = tenantAccess.IsMember
                        ? tenantAccess.Permissions
                        : new HashSet<string>(StringComparer.Ordinal);
                    tenantPermissions[userId] = tenantPerms;
                }
                var union = new HashSet<string>(tenantPerms, StringComparer.Ordinal);
                union.UnionWith(branchAccess.Permissions);
                if (Matches(definition, union))
                    recipients.Add(userId);
            }
        }

        return recipients.ToArray();
    }

    /// <summary>Single-user recheck used at every send attempt: the
    /// same rule as fan-out, for one recipient. A permission revoked
    /// (or a tenant suspended, for orders) after fan-out suppresses
    /// the retry.</summary>
    public async Task<bool> IsEligibleAsync(
        PushKindDefinition definition, string scope, Guid tenantId, Guid? branchId,
        Guid? subjectUserId, Guid userId, CancellationToken ct = default)
    {
        if (_access is null) return false;
        if (definition.SubjectOnly)
            return subjectUserId == userId && await IsMemberAsync(scope, tenantId, userId, ct);

        if (scope == NotificationScopes.Platform)
        {
            var platform = await _access.GetFreshAccessAsync(
                userId, AccessScope.ForPlatform(AccessScope.PlatformId), ct);
            return platform.IsMember && Matches(definition, platform.Permissions);
        }

        var status = await TenantStatusAsync(tenantId, ct);
        if (!IsOpen(status)) return false;
        if (status == "Suspended" && !CategoryAllowedWhileSuspended(definition))
            return false;

        var tenantAccess = await _access.GetFreshAccessAllowingSuspendedScopeAsync(
            userId, AccessScope.ForTenant(tenantId), ct);
        if (tenantAccess.IsMember && Matches(definition, tenantAccess.Permissions))
            return true;

        if (status == "Active" && branchId is { } bid
            && definition.AnyPermissions.Concat(definition.AllPermissions)
                .All(AccessScopePolicy.IsBranchAllowable)
            && await IsBranchUsableAsync(tenantId, bid, ct))
        {
            var branchAccess = await _access.GetFreshAccessAsync(
                userId, AccessScope.ForBranch(bid), ct);
            if (!branchAccess.IsMember) return false;
            var union = new HashSet<string>(
                tenantAccess.IsMember
                    ? tenantAccess.Permissions
                    : Array.Empty<string>(), StringComparer.Ordinal);
            union.UnionWith(branchAccess.Permissions);
            return Matches(definition, union);
        }
        return false;
    }

    /// <summary>Category eligibility for Settings (which toggles a
    /// caller may see/set): permission-derived, never role-derived.
    /// Security is eligible for every member; platform_ops only on
    /// the platform plane; orders/billing only on the tenant plane.
    /// While the tenant is Suspended only billing + security are
    /// eligible (orders toggles return on reactivation; stored
    /// preferences are untouched).</summary>
    public async Task<IReadOnlyList<string>> EligibleCategoriesAsync(
        string scope, Guid tenantId, Guid userId, CancellationToken ct = default)
    {
        var eligible = new List<string>();
        if (_access is null) return eligible;

        if (scope == NotificationScopes.Platform)
        {
            var platform = await _access.GetFreshAccessAsync(
                userId, AccessScope.ForPlatform(AccessScope.PlatformId), ct);
            if (!platform.IsMember) return eligible;
            if (platform.Has(NotificationPermissionNames.PlatformSubscriptionsManage)
                || platform.Has(NotificationPermissionNames.PlatformFeatureFlagsManage))
                eligible.Add(NotificationCategories.PlatformOps);
            eligible.Add(NotificationCategories.Security);
            return eligible;
        }

        var status = await TenantStatusAsync(tenantId, ct);
        if (!IsOpen(status)) return eligible;

        var tenantAccess = await _access.GetFreshAccessAllowingSuspendedScopeAsync(
            userId, AccessScope.ForTenant(tenantId), ct);
        // A branch-only member may hold no tenant-scope assignment at
        // all; tenant membership (the membership reader) is the gate,
        // branch grants below still unlock the orders toggle.
        if (!tenantAccess.IsMember
            && !await IsMemberAsync(scope, tenantId, userId, ct))
            return eligible;

        if (status == "Active")
        {
            var orders = tenantAccess.Has(NotificationPermissionNames.OrdersView)
                || tenantAccess.Has(NotificationPermissionNames.KitchenView);
            if (!orders)
            {
                // Branch-only holders: any branch of THIS tenant where
                // they hold an order permission (validator-proven, so a
                // branch of another tenant never unlocks the toggle).
                foreach (var branch in await _access.GetBranchAccessAsync(userId, ct))
                {
                    if (!branch.Permissions.Contains(NotificationPermissionNames.OrdersView)
                        && !branch.Permissions.Contains(NotificationPermissionNames.KitchenView))
                        continue;
                    if (await IsBranchUsableAsync(tenantId, branch.BranchId, ct))
                    {
                        orders = true;
                        break;
                    }
                }
            }
            if (orders) eligible.Add(NotificationCategories.Orders);
        }
        if (tenantAccess.Has(NotificationPermissionNames.SubscriptionView))
            eligible.Add(NotificationCategories.Billing);
        eligible.Add(NotificationCategories.Security);
        return eligible;
    }

    public async Task<bool> IsMemberAsync(
        string scope, Guid tenantId, Guid userId, CancellationToken ct = default)
    {
        if (scope == NotificationScopes.Platform)
        {
            if (_access is null) return false;
            var platform = await _access.GetFreshAccessAsync(
                userId, AccessScope.ForPlatform(AccessScope.PlatformId), ct);
            return platform.IsMember;
        }
        if (_members is null) return false;
        if (!IsOpen(await TenantStatusAsync(tenantId, ct))) return false;
        return await _members.FindAllowingSuspendedTenantAsync(tenantId, userId, ct) is not null;
    }

    /// <summary>Fresh platform-plane permission verdict for one
    /// user (member AND holding the named permission in platform
    /// scope). Fail closed when Access is not composed. Used by
    /// platform surfaces narrower than mere membership — e.g. the
    /// Requests read state, which keys on
    /// platform.subscriptions.manage exactly like the surface the
    /// keys point at.</summary>
    public async Task<bool> HasPlatformPermissionAsync(
        Guid userId, string permission, CancellationToken ct = default)
    {
        if (_access is null) return false;
        var platform = await _access.GetFreshAccessAsync(
            userId, AccessScope.ForPlatform(AccessScope.PlatformId), ct);
        return platform.IsMember && platform.Has(permission);
    }

    /// <summary>Kitchen-only NewOrder recipient (kitchen.view without
    /// orders.view in either scope): their deep link is the kitchen
    /// queue, not an order page they cannot open. Resolved fresh at
    /// dispatch, per delivery.</summary>
    public async Task<bool> IsKitchenOnlyRecipientAsync(
        Guid tenantId, Guid? branchId, Guid userId, CancellationToken ct = default)
    {
        if (_access is null) return false;
        var tenantAccess = await _access.GetFreshAccessAllowingSuspendedScopeAsync(
            userId, AccessScope.ForTenant(tenantId), ct);
        var kitchen = tenantAccess.Has(NotificationPermissionNames.KitchenView);
        if (tenantAccess.Has(NotificationPermissionNames.OrdersView)) return false;
        if (branchId is { } bid && await IsBranchUsableAsync(tenantId, bid, ct))
        {
            var branchAccess = await _access.GetFreshAccessAsync(
                userId, AccessScope.ForBranch(bid), ct);
            if (branchAccess.Has(NotificationPermissionNames.OrdersView)) return false;
            kitchen = kitchen || branchAccess.Has(NotificationPermissionNames.KitchenView);
        }
        return kitchen;
    }

    private async Task<bool> IsBranchUsableAsync(Guid tenantId, Guid branchId, CancellationToken ct)
    {
        // No validator composed = branch leg fails closed (the
        // guard precedent); tenant-wide grants are unaffected.
        if (_branchValidator is null) return false;
        var info = await _branchValidator.ValidateAsync(tenantId, branchId, ct);
        // Closed denies all branch grants; Suspended denies
        // operational permissions (only access cleanup resolves).
        return info is not null && !info.IsClosed && !info.IsSuspended;
    }

    private static bool Matches(PushKindDefinition definition, IReadOnlySet<string> permissions)
    {
        if (definition.AllPermissions.Count > 0)
            return definition.AllPermissions.All(permissions.Contains);
        return definition.AnyPermissions.Any(permissions.Contains);
    }
}
