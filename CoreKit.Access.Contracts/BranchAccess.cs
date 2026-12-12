namespace CoreKit.Access.Contracts;

/// <summary>
/// Branch-scope contracts (D-153). A branch is a third Access scope beside
/// tenant and platform: roles/assignments carry ScopeType="branch",
/// ScopeId=branchId in the existing tables. Tenant scope stays store-wide
/// (one store per tenant); there is deliberately no store scope.
/// Access itself knows nothing about Store/Tenant rows — the host
/// (Integration) supplies <see cref="IBranchScopeValidator"/> and the
/// branch membership provider over the owning modules' public readers.
/// </summary>
public sealed record BranchScopeInfo(Guid BranchId, Guid TenantId, string Status)
{
    public bool IsClosed => string.Equals(Status, "Closed", StringComparison.OrdinalIgnoreCase);
    public bool IsSuspended => string.Equals(Status, "Suspended", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Proves a branch belongs to a tenant. Null = missing or foreign
/// (indistinguishable, fail closed).</summary>
public interface IBranchScopeValidator
{
    Task<BranchScopeInfo?> ValidateAsync(Guid tenantId, Guid branchId, CancellationToken ct = default);
}

/// <summary>The branch the client selected for this request (X-Branch-Id
/// header). Selection only — every grant still validates the branch
/// belongs to the resolved tenant and the user holds a branch assignment.</summary>
public interface IBranchContext
{
    Guid? BranchId { get; }
    bool HeaderPresent { get; }
}

/// <summary>One branch the user holds assignments in, with the effective
/// branch-scope roles/permissions (branch-allowable set only).</summary>
public sealed record BranchAccessDto(
    Guid BranchId, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions);

/// <summary>One assignment row in a scope (trusted server callers that have
/// already authorized their operation, like IAccessService.ListRolesAsync).</summary>
public sealed record ScopeAssignmentDto(Guid UserId, Guid RoleId, string RoleName, long MembershipGeneration = 0);

/// <summary>
/// Resource-level branch authorization for modules: passes when the caller
/// holds the permission tenant-wide OR holds it in that exact branch
/// (branch-allowable permissions only, branch proven in-tenant, Closed
/// denies, Suspended denies except assignment/role reads for cleanup).
/// A route/query branchId different from the caller's assigned branch
/// therefore denies even when X-Branch-Id names an assigned branch.
/// </summary>
public interface IBranchAccessGuard
{
    Task<bool> HasPermissionForBranchAsync(
        Guid branchId, string permission, bool fresh = false, CancellationToken ct = default);

    /// <summary>Tenant-scope permission only (no branch union). For
    /// tenant-wide surfaces a branch grant must never unlock.</summary>
    Task<bool> HasTenantPermissionAsync(
        string permission, bool fresh = false, CancellationToken ct = default);

    /// <summary>Null = tenant-wide permission (unrestricted). Otherwise the
    /// branches where the caller holds the permission (possibly empty) —
    /// list/report queries intersect with this set.</summary>
    Task<IReadOnlyList<Guid>?> AuthorizedBranchIdsAsync(
        string permission, CancellationToken ct = default);
}
