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
    private readonly IAccessMembership? _membership;

    public AccessGuard(
        IAccessScopeContext scopeContext,
        IAccessCurrentUser actor,
        IAccessService access,
        IAuthorityPolicy authority,
        IRlsSystemScope? rls = null,
        IAccessMembership? membership = null)
    {
        _scopeContext = scopeContext;
        _actor = actor;
        _access = access;
        _authority = authority;
        _rls = rls;
        _membership = membership;
    }

    /// <summary>FA-DB-01 check-then-scope for the platform self read
    /// (GET /platform/access/me), which needs platform scope but no
    /// specific permission: the caller's OWN platform membership is
    /// confirmed against the database (system scope, the
    /// RequirePlatformScopePermissionAsync precedent - only the caller's
    /// own membership row is read) before any platform scope is
    /// established. Fail closed when membership cannot be proven.</summary>
    public async Task<bool> IsPlatformMemberAsync(CancellationToken ct)
    {
        if (!_actor.IsAuthenticated || _actor.UserId is not { } userId
            || userId == Guid.Empty || _membership is null)
            return false;
        using var system = _rls?.EnterSystem();
        return await _membership.FindAsync(
            AccessScope.ForPlatform(AccessScope.PlatformId), userId, ct) is not null;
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
        // limited roles. Only the caller's own access rows are read here.
        // After this check passes, the endpoint filter enters system
        // scope for the handler itself (FA-DB-01 must-fix in
        // RequirePlatformScopePermissionFilter); this check never does
        // so on failure. Null (no-op) while RLS is disabled.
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