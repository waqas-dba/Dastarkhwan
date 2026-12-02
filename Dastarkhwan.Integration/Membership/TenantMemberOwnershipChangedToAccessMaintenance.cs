using CoreKit.Access.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

public sealed class TenantMemberOwnershipChangedToAccessMaintenance : ITenantIntegrationEventHandler<TenantMemberOwnershipChanged>
{
    private readonly IAccessMaintenance _maintenance;
    private readonly ITenantMembershipReader _members;

    public TenantMemberOwnershipChangedToAccessMaintenance(IAccessMaintenance maintenance, ITenantMembershipReader members)
    {
        _maintenance = maintenance ?? throw new ArgumentNullException(nameof(maintenance));
        _members = members ?? throw new ArgumentNullException(nameof(members));
    }

    public async Task HandleAsync(TenantMemberOwnershipChanged integrationEvent, CancellationToken ct = default)
    {
        var current = await _members.FindFreshAsync(integrationEvent.TenantId, integrationEvent.UserId, ct);
        await _maintenance.SetSystemRoleAsync(
            AccessScope.ForTenant(integrationEvent.TenantId), integrationEvent.UserId,
            "Owner", integrationEvent.IsOwner && current?.IsOwner == true, ct);
    }
}
