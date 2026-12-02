using CoreKit.Access.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

public sealed class TenantActivatedToAccessMaintenance : ITenantIntegrationEventHandler<TenantStatusChanged>
{
    private readonly ITenantMembershipQuery _memberships;
    private readonly ITenantMembershipReader _members;
    private readonly IAccessMaintenance _maintenance;

    public TenantActivatedToAccessMaintenance(
        ITenantMembershipQuery memberships,
        ITenantMembershipReader members,
        IAccessMaintenance maintenance)
    {
        _memberships = memberships ?? throw new ArgumentNullException(nameof(memberships));
        _members = members ?? throw new ArgumentNullException(nameof(members));
        _maintenance = maintenance ?? throw new ArgumentNullException(nameof(maintenance));
    }

    public async Task HandleAsync(TenantStatusChanged integrationEvent, CancellationToken ct = default)
    {
        if (!string.Equals(integrationEvent.Status, "Active", StringComparison.OrdinalIgnoreCase))
            return;

        var scope = AccessScope.ForTenant(integrationEvent.TenantId);
        await _maintenance.ProvisionScopeAsync(scope, ct);

        var tenantMembers = await _memberships.ListForTenantAsync(integrationEvent.TenantId, ct);
        foreach (var member in tenantMembers.Where(candidate => candidate.IsActive && candidate.IsOwner))
        {
            var current = await _members.FindFreshAsync(integrationEvent.TenantId, member.UserId, ct);
            await _maintenance.SetSystemRoleAsync(
                scope, member.UserId, "Owner", current?.IsOwner == true, ct);
        }

        // Two-directional: a member demoted before this activation must not keep the Owner role.
        await OwnerRoleRevocation.RevokeStaleOwnerRolesAsync(
            _maintenance, _members, integrationEvent.TenantId, tenantMembers, ct);
    }
}
