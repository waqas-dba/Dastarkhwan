using CoreKit.Access.Contracts;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// The revoke half of two-directional owner reconciliation (review R3). The grant pass only
/// ever adds the Owner system role; without this pass a user demoted in Tenant whose
/// ownership-changed event was lost would keep the Access Owner role indefinitely.
/// </summary>
internal static class OwnerRoleRevocation
{
    /// <summary>
    /// Removes the Owner system role from active tenant members who hold it but are not
    /// owners. Only members who currently hold the role are checked, and revocation happens
    /// only on positive fresh evidence of non-ownership: a fresh membership read that returns
    /// a member with <c>IsOwner == false</c>. A missing or owner-positive fresh read never
    /// revokes — revocation on uncertainty could lock a business out of its own tenant.
    /// </summary>
    public static async Task RevokeStaleOwnerRolesAsync(
        IAccessMaintenance maintenance,
        ITenantMembershipReader membershipReader,
        Guid tenantId,
        IReadOnlyList<TenantMemberSummary> memberships,
        CancellationToken ct = default)
    {
        var scope = AccessScope.ForTenant(tenantId);
        var holders = await maintenance.ListUserIdsWithRoleAsync(scope, "Owner", ct);
        if (holders.Count == 0)
            return;

        var holderSet = holders.ToHashSet();
        foreach (var member in memberships.Where(
                     candidate => candidate.IsActive && !candidate.IsOwner && holderSet.Contains(candidate.UserId)))
        {
            var current = await membershipReader.FindFreshAsync(tenantId, member.UserId, ct);
            if (current is { IsOwner: false })
                await maintenance.SetSystemRoleAsync(scope, member.UserId, "Owner", false, ct);
        }
    }
}
