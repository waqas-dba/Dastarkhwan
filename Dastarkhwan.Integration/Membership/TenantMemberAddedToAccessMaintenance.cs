using CoreKit.Access.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

public sealed class TenantMemberAddedToAccessMaintenance : ITenantIntegrationEventHandler<TenantMemberAdded>
{
    private readonly IAccessMaintenance _maintenance;
    private readonly ITenantMembershipReader _members;

    public TenantMemberAddedToAccessMaintenance(IAccessMaintenance maintenance, ITenantMembershipReader members)
    {
        _maintenance = maintenance ?? throw new ArgumentNullException(nameof(maintenance));
        _members = members ?? throw new ArgumentNullException(nameof(members));
    }

    public async Task HandleAsync(TenantMemberAdded integrationEvent, CancellationToken ct = default)
    {
        var current = await _members.FindFreshAsync(integrationEvent.TenantId, integrationEvent.UserId, ct);
        await _maintenance.SetSystemRoleAsync(
            AccessScope.ForTenant(integrationEvent.TenantId), integrationEvent.UserId,
            "Owner", integrationEvent.IsOwner && current?.IsOwner == true, ct);
    }
}
