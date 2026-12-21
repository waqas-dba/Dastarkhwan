namespace CoreKit.Access.Tests;

/// <summary>
/// P1-2 regression (independent review): billing/security push
/// recipients for a Suspended tenant resolved nobody, because fresh
/// access membership is Active-only. The narrow
/// allowing-suspended leg resolves the same roles/permissions with
/// only the membership lookup widened; ordinary fresh access is
/// unchanged. Real AccessService + real AccessMembership aggregator;
/// the membership registry fake models the tenant provider's two
/// legs distinctly.
/// </summary>
public sealed class SuspendedScopeAccessTests : IDisposable
{
    private readonly TestEnv _env = new();
    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task Suspended_scope_resolves_only_through_notifications_leg()
    {
        var user = Guid.NewGuid();
        var role = _env.AddRole("Billing", new[] { "products.view", "products.manage" });
        _env.Assign(user, role);
        _env.Membership.Set(_env.Scope, user);
        _env.Membership.SuspendScope(_env.Scope);

        // Ordinary authorization leg: dead for a suspended tenant.
        var ordinary = await _env.Access.GetFreshAccessAsync(user, _env.Scope);
        Assert.False(ordinary.IsMember);
        Assert.Empty(ordinary.Permissions);

        // Notifications leg: same resolution, manage⇒view included.
        var notifications = await _env.Access
            .GetFreshAccessAllowingSuspendedScopeAsync(user, _env.Scope);
        Assert.True(notifications.IsMember);
        Assert.True(notifications.Has("products.view"));
        Assert.True(notifications.Has("products.manage"));
    }

    [Fact]
    public async Task Active_scope_answers_identically_on_both_legs()
    {
        var user = Guid.NewGuid();
        var role = _env.AddRole("Cashier2", new[] { "products.view" });
        _env.Assign(user, role);
        _env.Membership.Set(_env.Scope, user);

        var ordinary = await _env.Access.GetFreshAccessAsync(user, _env.Scope);
        var notifications = await _env.Access
            .GetFreshAccessAllowingSuspendedScopeAsync(user, _env.Scope);
        Assert.True(ordinary.IsMember);
        Assert.Equal(ordinary.Permissions, notifications.Permissions);
    }

    private sealed class SuspendedCapableProvider : IScopeMembershipProvider,
        ISuspendedScopeMembershipProvider
    {
        public string ScopeType => AccessScope.TenantType;
        public Task<AccessMember?> FindAsync(Guid scopeId, Guid userId, CancellationToken ct = default)
            => Task.FromResult<AccessMember?>(null); // Active-only ordinary leg
        public Task<AccessMember?> FindAllowingSuspendedScopeAsync(
            Guid scopeId, Guid userId, CancellationToken ct = default)
            => Task.FromResult<AccessMember?>(new AccessMember(false, 1));
        public Task<IReadOnlyList<AccessScope>> ListScopesForUserAsync(
            Guid userId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AccessScope>>(Array.Empty<AccessScope>());
    }

    private sealed class OrdinaryOnlyProvider : IScopeMembershipProvider
    {
        public string ScopeType => AccessScope.BranchType;
        public Task<AccessMember?> FindAsync(Guid scopeId, Guid userId, CancellationToken ct = default)
            => Task.FromResult<AccessMember?>(null);
        public Task<IReadOnlyList<AccessScope>> ListScopesForUserAsync(
            Guid userId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AccessScope>>(Array.Empty<AccessScope>());
    }

    [Fact]
    public async Task Aggregator_widens_only_providers_that_opt_in()
    {
        var membership = new AccessMembership(new IScopeMembershipProvider[]
        {
            new SuspendedCapableProvider(),
            new OrdinaryOnlyProvider(),
        });
        var user = Guid.NewGuid();
        var tenantScope = AccessScope.ForTenant(Guid.NewGuid());
        var branchScope = AccessScope.ForBranch(Guid.NewGuid());

        Assert.Null(await membership.FindAsync(tenantScope, user));
        Assert.NotNull(await membership
            .FindAllowingSuspendedScopeAsync(tenantScope, user));
        // Branch provider never opted in: no widening.
        Assert.Null(await membership
            .FindAllowingSuspendedScopeAsync(branchScope, user));
        // Unknown scope type fails closed on both legs.
        Assert.Null(await membership.FindAllowingSuspendedScopeAsync(
            new AccessScope("nope", Guid.NewGuid()), user));
    }
}
