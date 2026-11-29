using CoreKit.Access.Contracts;
using CoreKit.Access.Persistence;
using CoreKit.Tenant.Abstractions;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Bridges the Tenant module's membership fallback to the Access module's
/// platform administrator assignments.
/// </summary>
public sealed class AccessPlatformAdminMembershipResolver : IPlatformAdminMembershipResolver
{
    private readonly IAccessAssignmentRepository _assignments;

    public AccessPlatformAdminMembershipResolver(IAccessAssignmentRepository assignments)
    {
        _assignments = assignments;
    }

    public async Task<bool> IsPlatformAdminAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty) return false;

        var scope = AccessScope.ForPlatform(AccessScope.PlatformId);
        var adminRoleName = PlatformInvariants.AdministratorRoleName.Trim().ToUpperInvariant();

        var admins = await _assignments.ListUserIdsWithRoleAsync(scope, adminRoleName, null, ct);
        return admins.Contains(userId);
    }
}
