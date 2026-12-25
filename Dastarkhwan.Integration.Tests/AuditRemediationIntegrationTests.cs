using CoreKit.Access.Contracts;
using CoreKit.Tenant.Abstractions;
using Dastarkhwan.Integration.Membership;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>Audit remediation 2026-12-12: A-09 stale membership events
/// decide from fresh membership only; A-11 data-erasure fresh authority.</summary>
public sealed class AuditRemediationIntegrationTests
{
    [Fact]
    public void Data_erasure_requires_fresh_authority()
    {
        var permissions = new PlatformSensitiveAuthorityContributor()
            .GetFreshAuthorityPermissions().ToList();
        Assert.Contains("platform.orders.data_erasure", permissions);
    }

    /// <summary>BILL-12 P2 pin: commission money authority must stay
    /// in the fresh-authority list AND registered through the real
    /// composition, so a revoked platform.commission.manage key
    /// fails immediately instead of riding the access cache
    /// (mechanism proven generically by Access FreshAuthorityTests).</summary>
    [Fact]
    public void Commission_manage_requires_fresh_authority()
    {
        var permissions = new PlatformSensitiveAuthorityContributor()
            .GetFreshAuthorityPermissions().ToList();
        Assert.Contains("platform.commission.manage", permissions);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDastarkhwanIntegration();
        using var provider = services.BuildServiceProvider();
        var composed = provider
            .GetServices<IAuthorityPolicyContributor>()
            .SelectMany(c => c.GetFreshAuthorityPermissions())
            .ToList();
        Assert.Contains("platform.commission.manage", composed);
    }

    [Fact]
    public async Task Stale_ownership_event_cannot_veto_current_owner()
    {
        var maintenance = new RecordingMaintenance();
        var members = new StubMembers(new TenantMemberInfo(IsOwner: true));
        var handler = new TenantMemberOwnershipChangedToAccessMaintenance(maintenance, members);
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        // Replayed/out-of-order event says IsOwner=false, but fresh
        // membership says the user IS the owner now.
        await handler.HandleAsync(new TenantMemberOwnershipChanged(
            tenantId, userId, IsOwner: false, DateTime.UtcNow));

        var call = Assert.Single(maintenance.Calls);
        Assert.Equal("Owner", call.RoleName);
        Assert.True(call.ShouldHaveRole);
    }

    [Fact]
    public async Task Stale_added_event_cannot_grant_owner_to_non_owner()
    {
        var maintenance = new RecordingMaintenance();
        var members = new StubMembers(new TenantMemberInfo(IsOwner: false));
        var handler = new TenantMemberAddedToAccessMaintenance(maintenance, members);

        await handler.HandleAsync(new TenantMemberAdded(
            Guid.NewGuid(), Guid.NewGuid(), IsOwner: true, DateTime.UtcNow));

        var call = Assert.Single(maintenance.Calls);
        Assert.Equal("Owner", call.RoleName);
        Assert.False(call.ShouldHaveRole);
    }

    private sealed class StubMembers(TenantMemberInfo? info) : ITenantMembershipReader
    {
        public Task<TenantMemberInfo?> FindAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
            => Task.FromResult(info);
        public Task<TenantMemberInfo?> FindFreshAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
            => Task.FromResult(info);
        public Task<IReadOnlyList<(Guid TenantId, bool IsOwner, long MembershipGeneration)>>
            ListForUserIncludingRemovedAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<(Guid, bool, long)>>(Array.Empty<(Guid, bool, long)>());
    }

    private sealed class RecordingMaintenance : IAccessMaintenance
    {
        public List<(string RoleName, bool ShouldHaveRole)> Calls { get; } = new();
        public Task SetSystemRoleAsync(AccessScope scope, Guid userId, string roleName,
            bool shouldHaveRole, CancellationToken ct = default)
        {
            Calls.Add((roleName, shouldHaveRole));
            return Task.CompletedTask;
        }
        public Task RevokeTenantMembershipAsync(Guid tenantId, Guid userId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveUserAsync(AccessScope scope, Guid userId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveUserFromAllScopesAsync(Guid userId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveScopeAsync(AccessScope scope, CancellationToken ct = default) => Task.CompletedTask;
        public Task ProvisionScopeAsync(AccessScope scope, CancellationToken ct = default) => Task.CompletedTask;
        public Task AddPlatformMemberAsync(Guid userId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemovePlatformMemberAsync(Guid userId, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetPlatformUserRolesAsync(Guid userId, IReadOnlyCollection<Guid> roleIds, CancellationToken ct = default) => Task.CompletedTask;
        public Task InvalidateUserAccessAsync(AccessScope scope, Guid userId, CancellationToken ct = default) => Task.CompletedTask;
    }
}
