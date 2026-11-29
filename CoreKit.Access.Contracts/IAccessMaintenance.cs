namespace CoreKit.Access.Contracts;

public interface IAccessMaintenance
{
    Task RemoveUserAsync(AccessScope scope, Guid userId, CancellationToken ct = default);
    Task RemoveUserFromAllScopesAsync(Guid userId, CancellationToken ct = default);
    Task RemoveScopeAsync(AccessScope scope, CancellationToken ct = default);
    Task ProvisionScopeAsync(AccessScope scope, CancellationToken ct = default);
    Task AddPlatformMemberAsync(Guid userId, CancellationToken ct = default);
    Task RemovePlatformMemberAsync(Guid userId, CancellationToken ct = default);
    Task SetPlatformUserRolesAsync(
        Guid userId, IReadOnlyCollection<Guid> roleIds, CancellationToken ct = default);
    Task InvalidateUserAccessAsync(AccessScope scope, Guid userId, CancellationToken ct = default);
}
