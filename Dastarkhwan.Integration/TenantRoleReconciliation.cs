using CoreKit.Access.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Tenant.Abstractions;
using Dastarkhwan.Integration.Membership;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dastarkhwan.Integration;

/// <summary>
/// Safety net for default role provisioning. A new tenant normally gets its roles from the in-process
/// <c>TenantCreatedToAccessProvision</c> handler, which runs after the tenant is saved and cannot undo it if
/// it fails. This startup pass provisions any tenant that still has no roles.
/// </summary>
public static class TenantRoleReconciliation
{
    /// <summary>
    /// Provisions default roles for every tenant that has none. Provisioning is idempotent (a scope that
    /// already has roles is skipped), so running this on every start is safe. One failing tenant is logged and
    /// does not stop the others.
    /// </summary>
    public static async Task ReconcileTenantRolesAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        using var scope = services.CreateScope();
        // Enter RLS system scope so startup cross-tenant reconciliation reads and role writes
        // are not filtered out by the FORCE RLS policies (registered unconditionally;
        // Access:Rls:Enabled gates only the §9 activation probe).
        using var rlsSystemScope = scope.ServiceProvider.GetService<IRlsSystemScope>()?.EnterSystem();
        var tenantLookup = scope.ServiceProvider.GetRequiredService<ITenantIdLookup>();
        var membershipQuery = scope.ServiceProvider.GetRequiredService<ITenantMembershipQuery>();
        var membershipReader = scope.ServiceProvider.GetRequiredService<ITenantMembershipReader>();
        var maintenance = scope.ServiceProvider.GetRequiredService<IAccessMaintenance>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Dastarkhwan.Integration.TenantRoleReconciliation");

        var tenantIds = await tenantLookup.ListAllTenantIdsAsync(ct);
        if (tenantIds.Count == 0)
        {
            logger.LogInformation("Tenant role reconciliation finished: 0 tenant(s) checked.");
            return;
        }

        var scopes = tenantIds.Select(AccessScope.ForTenant).ToList();
        try
        {
            await maintenance.ProvisionMissingScopesAsync(scopes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fall back to per-tenant provisioning so one bad tenant cannot mask healthy tenants.
            logger.LogWarning(ex, "Bulk tenant role reconciliation failed; falling back to per-tenant pass.");
            var checkedCount = 0;
            var failedCount = 0;
            foreach (var tenantScope in scopes)
            {
                try
                {
                    await maintenance.ProvisionScopeAsync(tenantScope, ct);
                    checkedCount++;
                }
                catch (Exception innerEx) when (innerEx is not OperationCanceledException)
                {
                    failedCount++;
                    logger.LogError(innerEx, "Provisioning default roles failed for tenant {TenantId}.", tenantScope.Id);
                }
            }

            logger.LogInformation(
                "Tenant role reconciliation finished: {Checked} tenant(s) checked, {Failed} failed.", checkedCount, failedCount);
        }

        // D-153: backfill branch role templates for existing branches
        // (idempotent, provision-once permissions).
        var branchResolver = scope.ServiceProvider.GetService<IStoreBranchScopeReader>();
        if (branchResolver is not null)
        {
            foreach (var tenantId in tenantIds)
            {
                try
                {
                    var branchIds = await branchResolver.ListBranchIdsAsync(tenantId, ct);
                    if (branchIds.Count > 0)
                        await maintenance.ProvisionMissingScopesAsync(
                            branchIds.Select(AccessScope.ForBranch).ToList(), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Provisioning branch roles failed for tenant {TenantId}.", tenantId);
                }
            }
        }

        var ownersChecked = 0;
        var ownerFailures = 0;
        foreach (var tenantId in tenantIds)
        {
            try
            {
                var tenantScope = AccessScope.ForTenant(tenantId);
                var memberships = await membershipQuery.ListForTenantAsync(tenantId, ct);
                foreach (var member in memberships.Where(candidate => candidate.IsActive && candidate.IsOwner))
                {
                    var current = await membershipReader.FindFreshAsync(tenantId, member.UserId, ct);
                    await maintenance.SetSystemRoleAsync(
                        tenantScope, member.UserId, "Owner", current?.IsOwner == true, ct);
                    ownersChecked++;
                }

                // Two-directional: demoted members who still hold the Owner role lose it here,
                // even if their ownership-changed event was never delivered.
                await OwnerRoleRevocation.RevokeStaleOwnerRolesAsync(
                    maintenance, membershipReader, tenantId, memberships, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ownerFailures++;
                logger.LogError(ex, "Owner role reconciliation failed for tenant {TenantId}.", tenantId);
            }
        }

        logger.LogInformation(
            "Tenant owner-role reconciliation finished: {Checked} owner(s) checked, {Failed} tenant(s) failed.",
            ownersChecked, ownerFailures);
    }
}
