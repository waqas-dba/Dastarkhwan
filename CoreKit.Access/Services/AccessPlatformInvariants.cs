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

    // "Last owner" means the last EFFECTIVE holder of the tenant scope's
    // Owner role: a holder counts only while they are still a member and
    // their assignment generation matches their own current membership
    // generation (the same rule effective-access resolution applies).
    // Audit A-10: the previous check filtered holders by the TARGET's
    // generation, so a legitimate second owner at a different generation
    // was invisible and removal was falsely refused. Counting every
    // assignment row instead would swing too far: a stale assignment left
    // by a removed owner would let the last active owner be stripped.
    // Matching each holder against their own generation is the exact rule.
    public static async Task<bool> IsSoleTenantOwnerAsync(
        IAccessAssignmentRepository assignments, AccessScope scope, Guid userId,
        Func<Guid, CancellationToken, Task<AccessMember?>> findMember,
        CancellationToken ct)
    {
        var holders = await assignments.ListHoldersWithRoleAsync(
            scope,
            AccessValidation.NormalizeName(TenantOwnerRoleName),
            ct);
        var effective = new List<Guid>();
        foreach (var holder in holders)
        {
            var member = await findMember(holder.UserId, ct);
            if (member is not null && member.MembershipGeneration == holder.MembershipGeneration)
                effective.Add(holder.UserId);
        }
        return effective.Count == 1 && effective[0] == userId;
    }
}
