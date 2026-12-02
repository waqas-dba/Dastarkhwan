namespace CoreKit.Access.Contracts;

public interface IAccessMaintenance
{
    Task RemoveUserAsync(AccessScope scope, Guid userId, CancellationToken ct = default);
    Task RemoveUserFromAllScopesAsync(Guid userId, CancellationToken ct = default);
    Task RemoveScopeAsync(AccessScope scope, CancellationToken ct = default);
    Task ProvisionScopeAsync(AccessScope scope, CancellationToken ct = default);
    Task SetSystemRoleAsync(
        AccessScope scope, Guid userId, string roleName, bool shouldHaveRole, CancellationToken ct = default);
    /// <summary>
    /// User ids currently holding the named role in a scope. Used by reconciliation to find
    /// stale system-role holders (for example a demoted tenant owner who still holds Owner).
    /// The default returns nobody, for maintenance fakes that do not track assignments.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListUserIdsWithRoleAsync(
        AccessScope scope, string roleName, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>());
    async Task ProvisionMissingScopesAsync(IReadOnlyCollection<AccessScope> scopes, CancellationToken ct = default)
    {
        foreach (var scope in scopes)
            await ProvisionScopeAsync(scope, ct);
    }
    Task AddPlatformMemberAsync(Guid userId, CancellationToken ct = default);
    Task RemovePlatformMemberAsync(Guid userId, CancellationToken ct = default);
    Task SetPlatformUserRolesAsync(
        Guid userId, IReadOnlyCollection<Guid> roleIds, CancellationToken ct = default);
    Task InvalidateUserAccessAsync(AccessScope scope, Guid userId, CancellationToken ct = default);
}
