using CoreKit.Access.Catalog;
using CoreKit.Access.Constants;
using CoreKit.Access.Contracts;
using CoreKit.Access.Extensions;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Constants;
using Dastarkhwan.Integration.Membership;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// Role template ownership (D-045): the "Owner" template has exactly one definition
/// site — the Web host's product catalog (AddProductPermissions), which is where an
/// owner granting role management and audit access (on top of the tenants.* set) is
/// pinned, in CoreKit.Access.Tests' ProductionTemplateCatalogTests. The Integration
/// registration declares the tenant and subscription permissions that template
/// grants, but contributes no role template itself, so the effective Owner template
/// never depends on the order contributions happen to run in.
/// </summary>
public sealed class OwnerTemplateOwnershipTests
{
    [Fact]
    public void IntegrationRegistration_DeclaresPermissions_ButDefinesNoRoleTemplates()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccess(new ConfigurationBuilder().Build());
        services.AddDastarkhwanIntegration();

        using var provider = services.BuildServiceProvider();
        var catalog = provider.GetRequiredService<AccessCatalog>();

        Assert.Empty(catalog.RoleTemplates);
        // Every permission the canonical Owner template grants is declared here (or
        // built into Access), so the Web host's single definition resolves.
        Assert.True(catalog.Contains(AccessPermissionNames.RolesManage));
        Assert.True(catalog.Contains(AccessPermissionNames.AuditRead));
        Assert.True(catalog.Contains(TenantPermissionNames.MembersManage));
        Assert.True(catalog.Contains(TenantPermissionNames.SettingsUpdate));
        Assert.True(catalog.Contains("subscription.view"));
        Assert.True(catalog.Contains("subscription.manage"));
        Assert.True(catalog.Contains("subscription.payments.submit"));
        Assert.True(catalog.Contains("store.view"));
        Assert.True(catalog.Contains("store.manage"));
        Assert.True(catalog.Contains("catalog.view"));
        Assert.True(catalog.Contains("catalog.manage"));
    }
}

/// <summary>
/// Two-directional reconciliation on tenant activation (review R3): a member who was demoted
/// in Tenant but still holds the Access Owner role must lose it when the tenant is activated,
/// while a genuine owner is (re)granted it.
/// </summary>
public sealed class TenantActivatedOwnerRevocationTests
{
    [Fact]
    public async Task Activation_GrantsTheRealOwner_AndRevokesADemotedMember()
    {
        var tenantId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var demotedId = Guid.NewGuid();

        var memberships = new FakeMembershipQuery(new[]
        {
            new TenantMemberSummary(tenantId, ownerId, IsOwner: true, IsActive: true, MembershipGeneration: 1),
            new TenantMemberSummary(tenantId, demotedId, IsOwner: false, IsActive: true, MembershipGeneration: 1)
        });
        var reader = new FakeMembershipReader(new Dictionary<Guid, TenantMemberInfo>
        {
            [ownerId] = new TenantMemberInfo(IsOwner: true, MembershipGeneration: 1),
            [demotedId] = new TenantMemberInfo(IsOwner: false, MembershipGeneration: 1)
        });
        var maintenance = new RecordingMaintenance(ownerHolders: new[] { demotedId });

        var handler = new TenantActivatedToAccessMaintenance(memberships, reader, maintenance);
        await handler.HandleAsync(new TenantStatusChanged(tenantId, "Active", DateTime.UtcNow));

        Assert.Contains((ownerId, "Owner", true), maintenance.SystemRoleCalls);
        Assert.Contains((demotedId, "Owner", false), maintenance.SystemRoleCalls);
    }

    [Fact]
    public async Task Activation_DoesNotRevoke_WhenTheFreshReadStillSaysOwner()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        // The (possibly stale) member list says "not owner", but the fresh read disagrees:
        // revocation on uncertainty could lock a business out of its own tenant, so no revoke.
        var memberships = new FakeMembershipQuery(new[]
        {
            new TenantMemberSummary(tenantId, userId, IsOwner: false, IsActive: true, MembershipGeneration: 1)
        });
        var reader = new FakeMembershipReader(new Dictionary<Guid, TenantMemberInfo>
        {
            [userId] = new TenantMemberInfo(IsOwner: true, MembershipGeneration: 1)
        });
        var maintenance = new RecordingMaintenance(ownerHolders: new[] { userId });

        var handler = new TenantActivatedToAccessMaintenance(memberships, reader, maintenance);
        await handler.HandleAsync(new TenantStatusChanged(tenantId, "Active", DateTime.UtcNow));

        Assert.DoesNotContain((userId, "Owner", false), maintenance.SystemRoleCalls);
    }

    private sealed class FakeMembershipQuery : ITenantMembershipQuery
    {
        private readonly IReadOnlyList<TenantMemberSummary> _members;

        public FakeMembershipQuery(IReadOnlyList<TenantMemberSummary> members) => _members = members;

        public Task<IReadOnlyList<TenantMemberSummary>> ListForTenantAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(_members);

        public Task<IReadOnlyList<TenantMemberSummary>> ListForUserAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<TenantMemberSummary>>(Array.Empty<TenantMemberSummary>());

        public Task<int> CountOwnersAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(_members.Count(m => m.IsOwner));

        public Task<Guid?> FindPreferredActiveTenantIdAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult<Guid?>(null);

        public Task<bool> IsSoleOwnerOfAnyActiveTenantAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult(false);
    }

    private sealed class FakeMembershipReader : ITenantMembershipReader
    {
        private readonly IReadOnlyDictionary<Guid, TenantMemberInfo> _byUser;

        public FakeMembershipReader(IReadOnlyDictionary<Guid, TenantMemberInfo> byUser) => _byUser = byUser;

        public Task<TenantMemberInfo?> FindAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
            => Task.FromResult(_byUser.TryGetValue(userId, out var info) ? info : null);

        public Task<TenantMemberInfo?> FindFreshAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
            => Task.FromResult(_byUser.TryGetValue(userId, out var info) ? info : null);

        public Task<IReadOnlyList<(Guid TenantId, bool IsOwner, long MembershipGeneration)>> ListForUserIncludingRemovedAsync(
            Guid userId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<(Guid TenantId, bool IsOwner, long MembershipGeneration)>>(
                new List<(Guid TenantId, bool IsOwner, long MembershipGeneration)>());
    }

    private sealed class RecordingMaintenance : IAccessMaintenance
    {
        private readonly IReadOnlyList<Guid> _ownerHolders;

        public RecordingMaintenance(IReadOnlyList<Guid> ownerHolders) => _ownerHolders = ownerHolders;

        public List<(Guid UserId, string RoleName, bool ShouldHaveRole)> SystemRoleCalls { get; } = new();

        public Task SetSystemRoleAsync(
            AccessScope scope, Guid userId, string roleName, bool shouldHaveRole, CancellationToken ct = default)
        {
            SystemRoleCalls.Add((userId, roleName, shouldHaveRole));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Guid>> ListUserIdsWithRoleAsync(
            AccessScope scope, string roleName, CancellationToken ct = default)
            => Task.FromResult(roleName == "Owner" ? _ownerHolders : Array.Empty<Guid>());

        public Task RemoveUserAsync(AccessScope scope, Guid userId, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task RemoveUserFromAllScopesAsync(Guid userId, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task RemoveScopeAsync(AccessScope scope, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task ProvisionScopeAsync(AccessScope scope, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task AddPlatformMemberAsync(Guid userId, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task RemovePlatformMemberAsync(Guid userId, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task SetPlatformUserRolesAsync(Guid userId, IReadOnlyCollection<Guid> roleIds, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task InvalidateUserAccessAsync(AccessScope scope, Guid userId, CancellationToken ct = default)
            => Task.CompletedTask;
    }
}
