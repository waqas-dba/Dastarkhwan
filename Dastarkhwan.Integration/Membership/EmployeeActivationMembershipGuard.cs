using CoreKit.Identity.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Review M5: Identity's activation-redemption membership port,
/// implemented over Tenant's fresh membership reader. FindFreshAsync
/// answers null for removed AND suspended (deactivated) members and
/// for inactive tenants, so a link issued before removal/suspension
/// — through any path, including the pre-existing tenant members
/// endpoint — cannot be redeemed afterwards.
/// </summary>
public sealed class EmployeeActivationMembershipGuard
    : IEmployeeActivationMembershipGuard
{
    private readonly ITenantMembershipReader? _members;

    // Optional port: a partial composition without Tenant fails
    // closed (no activation) rather than redeeming unchecked.
    public EmployeeActivationMembershipGuard(ITenantMembershipReader? members = null)
        => _members = members;

    public async Task<bool> IsActiveMemberAsync(
        Guid tenantId, Guid userId, CancellationToken ct = default)
    {
        if (_members is null || tenantId == Guid.Empty || userId == Guid.Empty)
            return false;
        try
        {
            return await _members.FindFreshAsync(tenantId, userId, ct) is not null;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}

/// <summary>
/// Review M5 (defense in depth beside the redemption guard): every
/// membership-removal path publishes TenantMemberRemoved — employee
/// deactivate (suspend), employee remove, and the pre-existing
/// tenant members endpoint alike — so revoking outstanding
/// activation links here covers all of them, not only the employee
/// endpoints. A failing handler is logged by the publisher and does
/// not undo the membership change; redemption still re-checks
/// membership, so a missed revoke cannot be redeemed.
/// </summary>
public sealed class TenantMemberRemovedToActivationRevoke
    : ITenantIntegrationEventHandler<TenantMemberRemoved>
{
    private readonly IEmployeeAccountProvisioner? _provisioner;

    public TenantMemberRemovedToActivationRevoke(
        IEmployeeAccountProvisioner? provisioner = null)
        => _provisioner = provisioner;

    public async Task HandleAsync(
        TenantMemberRemoved integrationEvent, CancellationToken ct = default)
    {
        if (_provisioner is not null)
            await _provisioner.RevokeActivationAsync(
                integrationEvent.UserId, integrationEvent.TenantId, ct);
    }
}
