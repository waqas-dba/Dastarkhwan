using CoreKit.Access.Constants;
using CoreKit.Access.Contracts;
using CoreKit.Access.Common;

namespace CoreKit.Access.Services;

internal sealed record AccessCall(AccessScope Scope, Guid UserId, EffectiveAccess Access);

internal sealed class AccessGuard
{
    private readonly IAccessScopeContext _scopeContext;
    private readonly IAccessCurrentUser _actor;
    private readonly IAccessService _access;
    private readonly IAuthorityPolicy _authority;
    private readonly IRlsSystemScope? _rls;

    public AccessGuard(
        IAccessScopeContext scopeContext,
        IAccessCurrentUser actor,
        IAccessService access,
        IAuthorityPolicy authority,
        IRlsSystemScope? rls = null)
    {
        _scopeContext = scopeContext;
        _actor = actor;
        _access = access;
        _authority = authority;
        _rls = rls;
    }

    public Task<AccessResult<AccessCall>> RequireAsync(string permission, CancellationToken ct)
    {
        if (_scopeContext.Current is not { } scope || !scope.IsValid)
            return Task.FromResult<AccessResult<AccessCall>>(AccessErrors.ScopeRequired);
        return RequireAsync(scope, permission, ct);
    }

    public async Task<AccessResult<AccessCall>> RequirePlatformScopePermissionAsync(
        string permission, CancellationToken ct)
    {
        // The check itself runs in RLS system scope (the RlsMiddleware
        // lookup precedent). By design (F-06/D-081) platform scope is only
        // established AFTER this check passes, and RlsMiddleware grants the
        // platform GUC only to holders of platform.members.manage — so
        // without this, FORCE RLS hides a limited member's own platform
        // role/assignment rows from the very query that must prove their
        // permission, and every fresh-authority platform permission
        // (subscriptions, tenants, identity users) is unpassable for
        // limited roles. Only the caller's own access rows are read here;
        // the endpoint's data queries still run under the normal posture.
        // Null (no-op) while RLS is disabled.
        using var system = _rls?.EnterSystem();
        return await RequireAsync(AccessScope.ForPlatform(AccessScope.PlatformId), permission, ct);
    }

    private async Task<AccessResult<AccessCall>> RequireAsync(
        AccessScope scope, string permission, CancellationToken ct)
    {
        if (!_actor.IsAuthenticated || _actor.UserId is not { } userId || userId == Guid.Empty)
            return AccessErrors.NotAuthenticated;

        var access = _authority.RequiresFreshAuthority(permission)
            ? await _access.GetFreshAccessAsync(userId, scope, ct)
            : await _access.GetAccessAsync(userId, scope, ct);

        return access.Has(permission)
            ? AccessResult.Success(new AccessCall(scope, userId, access))
            : AccessErrors.Denied;
    }

    public static bool Holds(EffectiveAccess actor, IEnumerable<string> permissions)
        => permissions.All(actor.Has);
}