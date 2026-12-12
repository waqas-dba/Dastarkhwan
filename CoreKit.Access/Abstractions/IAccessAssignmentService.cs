namespace CoreKit.Access.Abstractions;

using CoreKit.Access.Contracts;
using CoreKit.Access.Models;

/// <summary>Which roles people hold in the current scope.</summary>
public interface IAccessAssignmentService
{
    /// <summary>Needs access.assignments.read.</summary>
    Task<AccessResult<IReadOnlyList<AccessRoleDto>>> GetRolesAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Replaces the person's roles. Needs access.assignments.manage.</summary>
    Task<AccessResult<IReadOnlyList<AccessRoleDto>>> SetRolesAsync(
        Guid userId, SetAccessUserRolesRequest request, CancellationToken ct = default);

    /// <summary>D-153 explicit-scope read (branch roles of a user). The caller
    /// authorizes (tenant-or-branch assignments.read) before calling.</summary>
    Task<AccessResult<IReadOnlyList<AccessRoleDto>>> GetRolesInScopeAsync(
        AccessScope scope, Guid userId, CancellationToken ct = default);

    /// <summary>D-153 explicit-scope replace. The caller authorizes
    /// (tenant-or-branch assignments.manage) and supplies the actor's
    /// effective permission set for the subset/escalation rule; roles are
    /// scope-exact, so a branch replace can never assign tenant roles.</summary>
    Task<AccessResult<IReadOnlyList<AccessRoleDto>>> SetRolesInScopeAsync(
        AccessScope scope, Guid actorId, IReadOnlySet<string> actorPermissions,
        Guid userId, SetAccessUserRolesRequest request, CancellationToken ct = default);
}