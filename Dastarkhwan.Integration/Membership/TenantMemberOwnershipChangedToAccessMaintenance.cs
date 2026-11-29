using CoreKit.Access.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

public sealed class TenantMemberOwnershipChangedToAccessMaintenance : ITenantIntegrationEventHandler<TenantMemberOwnershipChanged>
{
    private readonly IAccessMaintenance _maintenance;

    public TenantMemberOwnershipChangedToAccessMaintenance(IAccessMaintenance maintenance)
    {
        _maintenance = maintenance ?? throw new ArgumentNullException(nameof(maintenance));
    }

    public async Task HandleAsync(TenantMemberOwnershipChanged integrationEvent, CancellationToken ct = default)
    {
        await _maintenance.InvalidateUserAccessAsync(
            AccessScope.ForTenant(integrationEvent.TenantId), integrationEvent.UserId, ct);
    }
}
