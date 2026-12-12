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
        // Audit A-09: decide from FRESH membership only. Outbox delivery
        // is at-least-once, so a replayed/out-of-order event carrying a
        // stale IsOwner=false must not veto the current owner state.
        var current = await _members.FindFreshAsync(integrationEvent.TenantId, integrationEvent.UserId, ct);
        await _maintenance.SetSystemRoleAsync(
            AccessScope.ForTenant(integrationEvent.TenantId), integrationEvent.UserId,
            "Owner", current?.IsOwner == true, ct);
    }
}
