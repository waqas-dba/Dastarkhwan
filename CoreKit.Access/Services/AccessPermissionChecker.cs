namespace CoreKit.Access.Services;

/// <summary>Lets any module ask "may the signed-in user do this here?" through Access.</summary>
internal sealed class AccessPermissionChecker : IPermissionChecker
{
    private readonly IAccessService _access;
    private readonly IAccessCurrentUser _actor;
    private readonly IAccessScopeContext _scopeContext;
    private readonly IRlsSystemScope? _rls;

    public AccessPermissionChecker(
        IAccessService access, IAccessCurrentUser actor, IAccessScopeContext scopeContext,
        IRlsSystemScope? rls = null)
    {
        _access = access;
        _actor = actor;
        _scopeContext = scopeContext;
        _rls = rls;
    }

    public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
        => _access.HasPermissionAsync(permission, ct);

    public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
        // D-153: fresh ambient check incl. the selected-branch union.
        => _access.HasFreshPermissionAsync(permission, ct);

    public async Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
    {
        // Fail closed: no user, or not authenticated, grants nothing.
        if (_actor.UserId is not { } userId || !_actor.IsAuthenticated)
            return false;

        // FA-DB-01: the check reads only the caller's own platform access
        // rows; run it in RLS system scope (AccessGuard precedent) so a
        // limited platform member's own rows are visible to the very query
        // that must prove the permission, without establishing any
        // platform scope before the check passes.
        using var system = _rls?.EnterSystem();
        return await _access.HasPermissionAsync(userId, AccessScope.ForPlatform(AccessScope.PlatformId), permission, ct);
    }
}
