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

    /// <summary>
    /// T4-02: "last administrator" means the last holder who can actually
    /// sign in. The assignment rows alone counted a deactivated or
    /// email-unconfirmed second administrator as cover for removing the
    /// only usable one — a routine offboarding sequence (deactivate B,
    /// then revoke/strip A) left the portal with zero sign-in-capable
    /// administrators. Holders are therefore filtered through the host's
    /// <see cref="IAccessUserDirectory.IsSignInCapableUserAsync"/> port
    /// (active + email-confirmed, + MFA-enrolled when the host requires
    /// MFA — REV-R2-02). Rules:
    /// - the target does not hold the role: not sole (nothing to protect);
    /// - the target holds it but cannot sign in: not sole — removing an
    ///   unusable holder loses no working administrator, and refusing
    ///   would block cleaning up exactly the stale holder;
    /// - another holder can sign in: not sole;
    /// - otherwise sole. With no directory wired the other holders are
    ///   unverifiable and never count as cover (fail closed, the D-154
    ///   seat-limit port posture): a composition without the port cannot
    ///   remove/strip an Administrator holder at all.
    /// Callers keep the administrators advisory lock around this check.
    /// </summary>
    public static async Task<bool> IsSoleAdministratorAsync(
        IAccessAssignmentRepository assignments, Guid userId,
        IAccessUserDirectory? users, CancellationToken ct)
    {
        var admins = await assignments.ListUserIdsWithRoleAsync(
            AccessScope.ForPlatform(AccessScope.PlatformId),
            AccessValidation.NormalizeName(AdministratorRoleName),
            null,
            ct);
        if (!admins.Contains(userId))
            return false;
        if (users is null)
            return true;
        if (!await users.IsSignInCapableUserAsync(userId, ct))
            return false;
        foreach (var other in admins)
        {
            if (other == userId)
                continue;
            if (await users.IsSignInCapableUserAsync(other, ct))
                return false;
        }
        return true;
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
