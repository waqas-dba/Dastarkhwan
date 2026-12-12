using CoreKit.Access.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Reacts to the <see cref="TenantMemberRemoved"/> integration event and clears the
/// removed person's effective-authorization state in Access. Without this handler a person who leaves
/// a tenant keeps their cached tenant-scoped permissions until the Access cache entry expires, because
/// Access resolves membership through <c>IAccessMembership</c>, which reads the Tenant membership
/// cache, and nothing invalidates the Access cache when the membership row changes.
/// </summary>
/// <remarks>
/// Runs in-process after the Tenant change is saved. It is trusted system code: it uses the unguarded
/// <c>IAccessMaintenance</c> interface, which performs no permission check. A failing handler is logged
/// by the publisher and does not undo the membership change.
/// </remarks>
public sealed class TenantMemberRemovedToAccessMaintenance : ITenantIntegrationEventHandler<TenantMemberRemoved>
{
    private readonly IAccessMaintenance _maintenance;
    private readonly IStoreBranchScopeReader? _branches;

    // IStoreBranchScopeReader is an optional port: partial compositions without
    // Store still remove tenant-scope access; branch-scope cleanup below
    // runs wherever Store is composed (the full host).
    public TenantMemberRemovedToAccessMaintenance(
        IAccessMaintenance maintenance, IStoreBranchScopeReader? branches = null)
    {
        _maintenance = maintenance ?? throw new ArgumentNullException(nameof(maintenance));
        _branches = branches;
    }

    public async Task HandleAsync(TenantMemberRemoved integrationEvent, CancellationToken ct = default)
    {
        // The scope is the tenant the person left. RemoveUserAsync deletes every role assignment the
        // person holds there and invalidates the Access cache entry, so the next authorization read
        // starts from a clean state.
        await _maintenance.RemoveUserAsync(
            AccessScope.ForTenant(integrationEvent.TenantId), integrationEvent.UserId, ct);

        // D-153: branch assignments are access in this tenant too — leaving
        // the tenant removes them from every branch of it (each removal also
        // invalidates that branch scope's cache entry). Assignments in other
        // tenants' branches are untouched: the branch list is tenant-scoped.
        if (_branches is not null)
        {
            foreach (var branchId in await _branches.ListBranchIdsAsync(integrationEvent.TenantId, ct))
                await _maintenance.RemoveUserAsync(
                    AccessScope.ForBranch(branchId), integrationEvent.UserId, ct);
        }
    }
}