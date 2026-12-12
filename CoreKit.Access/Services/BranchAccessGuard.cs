namespace CoreKit.Access.Services;

/// <summary>
/// D-153 resource-level branch guard. Tenant permission passes for any
/// branch of the tenant; otherwise the caller must hold the (branch-
/// allowable) permission in that exact branch, with the branch proven to
/// belong to the resolved tenant. Closed branches deny branch grants;
/// Suspended branches deny except assignment/role cleanup reads.
/// </summary>
internal sealed class BranchAccessGuard : IBranchAccessGuard
{
    private readonly IAccessService _access;
    private readonly IAccessCurrentUser _actor;
    private readonly IAccessScopeContext _scopeContext;
    private readonly IAccessAssignmentRepository _assignments;
    private readonly IBranchScopeValidator? _validator;

    public BranchAccessGuard(
        IAccessService access,
        IAccessCurrentUser actor,
        IAccessScopeContext scopeContext,
        IAccessAssignmentRepository assignments,
        IBranchScopeValidator? validator = null)
    {
        _access = access;
        _actor = actor;
        _scopeContext = scopeContext;
        _assignments = assignments;
        _validator = validator;
    }

    private bool TryActor(out Guid tenantId, out Guid userId)
    {
        tenantId = Guid.Empty;
        userId = Guid.Empty;
        if (_scopeContext.Current is not { Type: AccessScope.TenantType } scope
            || _actor.UserId is not { } id || id == Guid.Empty || !_actor.IsAuthenticated)
            return false;
        tenantId = scope.Id;
        userId = id;
        return true;
    }

    public async Task<bool> HasTenantPermissionAsync(
        string permission, bool fresh = false, CancellationToken ct = default)
    {
        if (!TryActor(out var tenantId, out var userId))
            return false;
        var access = fresh
            ? await _access.GetFreshAccessAsync(userId, AccessScope.ForTenant(tenantId), ct)
            : await _access.GetAccessAsync(userId, AccessScope.ForTenant(tenantId), ct);
        return access.Has(permission);
    }

    public async Task<bool> HasPermissionForBranchAsync(
        Guid branchId, string permission, bool fresh = false, CancellationToken ct = default)
    {
        if (branchId == Guid.Empty || !TryActor(out var tenantId, out var userId))
            return false;
        if (await HasTenantPermissionAsync(permission, fresh, ct))
        {
            // Tenant-wide grant still requires the branch to be this tenant's
            // when a validator is composed (foreign branch ≡ not found upstream;
            // here it simply never passes).
            return _validator is null
                || await _validator.ValidateAsync(tenantId, branchId, ct) is not null;
        }
        if (!AccessScopePolicy.IsBranchAllowable(permission) || _validator is null)
            return false;
        var info = await _validator.ValidateAsync(tenantId, branchId, ct);
        if (info is null || info.IsClosed
            || (info.IsSuspended && !AccessScopePolicy.SuspendedBranchPermissions.Contains(permission)))
            return false;
        var branchAccess = fresh
            ? await _access.GetFreshAccessAsync(userId, AccessScope.ForBranch(branchId), ct)
            : await _access.GetAccessAsync(userId, AccessScope.ForBranch(branchId), ct);
        return branchAccess.Has(permission);
    }

    public async Task<IReadOnlyList<Guid>?> AuthorizedBranchIdsAsync(
        string permission, CancellationToken ct = default)
    {
        if (!TryActor(out var tenantId, out var userId))
            return Array.Empty<Guid>();
        if (await HasTenantPermissionAsync(permission, fresh: false, ct))
            return null;
        if (!AccessScopePolicy.IsBranchAllowable(permission) || _validator is null)
            return Array.Empty<Guid>();
        var scopes = await _assignments.ListScopesForUserAsync(userId, ct);
        var result = new List<Guid>();
        foreach (var scope in scopes.Where(s => s.Type == AccessScope.BranchType))
        {
            if (await HasPermissionForBranchAsync(scope.Id, permission, fresh: false, ct))
                result.Add(scope.Id);
        }
        return result;
    }
}
