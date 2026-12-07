namespace CoreKit.Access.Services;

using CoreKit.Access.Contracts;

internal static class AccessPlatformInvariants
{
    public const string AdministratorRoleName = PlatformInvariants.AdministratorRoleName;

    public const string TenantOwnerRoleName = "Owner";

    public const string AdministratorsLockKey = PlatformInvariants.AdministratorsLockKey;

    // The lock must serialize everything that can change the scope's Owner set. The sole-owner
    // invariant is per scope, so the tenant key is per scope too: keying it per target user let two
    // concurrent calls stripping two *different* owners each see two owners and both pass,
    // leaving the tenant with none (ACC-01). Assignment changes are low-frequency admin
    // operations, so per-scope serialization costs nothing in practice.
    public static string AssignmentLockKey(AccessScope scope, Guid userId)
        => scope.Type == AccessScope.PlatformType
            ? AdministratorsLockKey
            : $"access.assign:{scope.Type}:{scope.Id:N}";

    public static async Task<bool> IsSoleAdministratorAsync(
        IAccessAssignmentRepository assignments, Guid userId, CancellationToken ct)
    {
        var admins = await assignments.ListUserIdsWithRoleAsync(
            AccessScope.ForPlatform(AccessScope.PlatformId),
            AccessValidation.NormalizeName(AdministratorRoleName),
            null,
            ct);
        return admins.Count == 1 && admins[0] == userId;
    }

    // Approximation, by design: Access cannot see Tenant's TenantMember.IsOwner flag, so
    // "last owner" here means the last user holding the tenant scope's Owner ROLE. Tenant-side
    // ownership and the Access Owner role are kept in sync by the membership-sync handlers and
    // reconciliation, so the two agree in practice; where they might drift, this guard is the
    // conservative direction (it can only refuse a removal, never allow an extra one).
    public static async Task<bool> IsSoleTenantOwnerAsync(
        IAccessAssignmentRepository assignments, AccessScope scope, Guid userId,
        long? membershipGeneration, CancellationToken ct)
    {
        var owners = await assignments.ListUserIdsWithRoleAsync(
            scope,
            AccessValidation.NormalizeName(TenantOwnerRoleName),
            membershipGeneration,
            ct);
        return owners.Count == 1 && owners[0] == userId;
    }
}
