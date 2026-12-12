using CoreKit.Access.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Reacts to the <see cref="TenantDeleted"/> integration event and removes everything Access holds for that
/// tenant scope: its roles, permissions and role assignments. Without it, a deleted tenant would leave its
/// authorization data behind.
/// </summary>
/// <remarks>
/// Runs in-process after the tenant deletion is saved. It is trusted system code and uses the unguarded
/// <c>IAccessMaintenance</c> interface. Removal is idempotent, so running it again is harmless.
/// </remarks>
public sealed class TenantDeletedToAccessCleanup : ITenantIntegrationEventHandler<TenantDeleted>
{
    private readonly IAccessMaintenance _maintenance;
    private readonly IStoreBranchScopeReader? _branches;

    // Optional port, same partial-composition rule as member removal.
    public TenantDeletedToAccessCleanup(
        IAccessMaintenance maintenance, IStoreBranchScopeReader? branches = null)
    {
        _maintenance = maintenance ?? throw new ArgumentNullException(nameof(maintenance));
        _branches = branches;
    }

    public async Task HandleAsync(TenantDeleted integrationEvent, CancellationToken ct = default)
    {
        await _maintenance.RemoveScopeAsync(AccessScope.ForTenant(integrationEvent.TenantId), ct);

        // D-153: the tenant's branch scopes are authorization data of the
        // deleted tenant too — remove their roles/assignments as well.
        if (_branches is not null)
        {
            foreach (var branchId in await _branches.ListBranchIdsAsync(integrationEvent.TenantId, ct))
                await _maintenance.RemoveScopeAsync(AccessScope.ForBranch(branchId), ct);
        }
    }
}