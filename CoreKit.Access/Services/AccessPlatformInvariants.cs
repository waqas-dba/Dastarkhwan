namespace CoreKit.Access.Services;

using CoreKit.Access.Contracts;

internal static class AccessPlatformInvariants
{
    public const string AdministratorRoleName = PlatformInvariants.AdministratorRoleName;

    public const string AdministratorsLockKey = PlatformInvariants.AdministratorsLockKey;

    public static string AssignmentLockKey(AccessScope scope, Guid userId)
        => scope.Type == AccessScope.PlatformType
            ? AdministratorsLockKey
            : $"access.assign:{scope.Type}:{scope.Id:N}:{userId:N}";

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
}
