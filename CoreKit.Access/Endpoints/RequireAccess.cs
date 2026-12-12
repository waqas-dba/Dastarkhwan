using CoreKit.Access.Abstractions;
using CoreKit.Access.Contracts;
using CoreKit.Access.Models;
using Microsoft.Extensions.DependencyInjection;

namespace CoreKit.Access.Endpoints;

public static class AccessEndpointFilterExtensions
{
    /// <summary>
    /// Protects any route of the host application:
    /// app.MapPost("/sales", ...).RequireAuthorization().RequireAccess("sales.create").
    /// The person must hold the permission in the scope of the request (for example their tenant).
    /// Answers 400 without a scope, 401 when not signed in, 403 without the permission.
    ///
    /// The filter is built per request through ActivatorUtilities against the request's own provider, the
    /// same mechanism AddEndpointFilter&lt;TFilter&gt; uses. That keeps the dependency graph constructor-injected
    /// and scoped to the request; reading services out of HttpContext.RequestServices inside the filter would
    /// hide the dependency and make the filter impossible to test or reason about.
    /// </summary>
    public static TBuilder RequireAccess<TBuilder>(this TBuilder builder, string permission)
        where TBuilder : IEndpointConventionBuilder
        => builder.AddEndpointFilterFactory((factoryContext, next) => context =>
        {
            var filter = ActivatorUtilities.CreateInstance<RequireAccessFilter>(
                context.HttpContext.RequestServices, permission);

            return filter.InvokeAsync(context, next);
        });

    /// <summary>
    /// Any-of variant of <see cref="RequireAccess{TBuilder}"/> (D-146A): the
    /// caller must hold at least ONE of the named permissions in the request
    /// scope. Used where a narrow permission and its broader parent both
    /// authorize the same surface (tables.view or store.view). Same
    /// fail-closed order and fresh-authority discipline per permission.
    /// </summary>
    public static TBuilder RequireAccessAny<TBuilder>(this TBuilder builder, params string[] permissions)
        where TBuilder : IEndpointConventionBuilder
        => builder.AddEndpointFilterFactory((factoryContext, next) => context =>
        {
            // The cast is load-bearing: CreateInstance takes params object[], and a bare
            // string[] converts to object[] by covariance, so each permission would arrive
            // as a separate argument and no constructor would match (every any-of endpoint
            // 500ed). Cast to object so the array itself is the single constructor argument.
            var filter = ActivatorUtilities.CreateInstance<RequireAccessFilter>(
                context.HttpContext.RequestServices, (object)permissions);

            return filter.InvokeAsync(context, next);
        });

    /// <summary>Authorizes against the fixed platform scope, even when the caller owns a tenant.</summary>
    public static TBuilder RequirePlatformScopePermission<TBuilder>(this TBuilder builder, string permission)
        where TBuilder : IEndpointConventionBuilder
        => builder.AddEndpointFilterFactory((factoryContext, next) => context =>
        {
            var filter = ActivatorUtilities.CreateInstance<RequirePlatformScopePermissionFilter>(
                context.HttpContext.RequestServices, permission);
            return filter.InvokeAsync(context, next);
        });

    /// <summary>
    /// Establishes fixed platform scope for an endpoint whose service performs its own platform
    /// permission check. Use only inside a host-restricted, PlatformBearer-protected route group.
    /// Contract (audit F-06, D-081): because the scope is established before the service runs,
    /// the service's FIRST Access query must be its own platform-permission check
    /// (AccessGuard.RequirePlatformScopePermissionAsync) — no other Access query may run
    /// before it. Prefer <see cref="RequirePlatformScopePermission{TBuilder}"/> wherever the
    /// permission is known at the route; it establishes scope only after the check passes.
    /// </summary>
    public static TBuilder UsePlatformScope<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
        => builder.AddEndpointFilter(async (context, next) =>
        {
            var items = context.HttpContext.Items;
            var hadPrevious = items.TryGetValue(AccessScopeContextItemKeys.PlatformScope, out var previous);
            items[AccessScopeContextItemKeys.PlatformScope] = true;
            try { return await next(context); }
            finally
            {
                if (hadPrevious) items[AccessScopeContextItemKeys.PlatformScope] = previous;
                else items.Remove(AccessScopeContextItemKeys.PlatformScope);
            }
        });
}

/// <summary>Checks platform authority explicitly and establishes platform scope for the endpoint call.</summary>
internal sealed class RequirePlatformScopePermissionFilter : IEndpointFilter
{
    private readonly string _permission;
    private readonly AccessGuard _guard;

    public RequirePlatformScopePermissionFilter(string permission, AccessGuard guard)
    {
        _permission = permission;
        _guard = guard;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        // The platform-scope item is established only AFTER the guard authorizes (audit
        // F-06, D-081): while the check runs, scope resolution must still see the
        // pre-authorization state, or any Access query the check triggers would take the
        // platform branch — privilege asserted before it is proven. The guard itself
        // needs no item: it passes the platform scope explicitly. A failed check
        // therefore never establishes platform scope at all.
        var result = await _guard.RequirePlatformScopePermissionAsync(_permission, context.HttpContext.RequestAborted);
        if (result.IsFailure)
            return result.Error!.ToHttpResult();

        var items = context.HttpContext.Items;
        var hadPrevious = items.TryGetValue(AccessScopeContextItemKeys.PlatformScope, out var previous);
        items[AccessScopeContextItemKeys.PlatformScope] = true;
        try
        {
            return await next(context);
        }
        finally
        {
            if (hadPrevious) items[AccessScopeContextItemKeys.PlatformScope] = previous;
            else items.Remove(AccessScopeContextItemKeys.PlatformScope);
        }
    }
}

/// <summary>
/// The authorization filter behind <see cref="AccessEndpointFilterExtensions.RequireAccess{TBuilder}"/>.
/// One instance per request, with every dependency supplied by the constructor from the request scope.
/// </summary>
public sealed class RequireAccessFilter : IEndpointFilter
{
    private readonly string[] _permissions;
    private readonly IAccessScopeContext _scopeContext;
    private readonly IAccessCurrentUser _currentUser;
    private readonly IAccessService _access;
    private readonly IAuthorityPolicy _authority;
    private readonly IBranchAccessGuard? _branchGuard;

    public RequireAccessFilter(
        string permission,
        IAccessScopeContext scopeContext,
        IAccessCurrentUser currentUser,
        IAccessService access,
        IAuthorityPolicy authority,
        IBranchAccessGuard? branchGuard = null)
        : this(new[] { permission }, scopeContext, currentUser, access, authority, branchGuard)
    {
    }

    public RequireAccessFilter(
        string[] permissions,
        IAccessScopeContext scopeContext,
        IAccessCurrentUser currentUser,
        IAccessService access,
        IAuthorityPolicy authority,
        IBranchAccessGuard? branchGuard = null)
    {
        _permissions = permissions;
        _scopeContext = scopeContext;
        _currentUser = currentUser;
        _access = access;
        _authority = authority;
        _branchGuard = branchGuard;
    }

    public async ValueTask<object?> InvokeAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        // Fail closed, in order: a missing scope means the request never reached a tenant or store,
        // and an unidentified caller cannot hold anything.
        if (_scopeContext.Current is null)
            return AccessErrors.ScopeRequired.ToHttpResult();

        if (_currentUser.UserId is not { } userId || userId == Guid.Empty || !_currentUser.IsAuthenticated)
            return AccessErrors.NotAuthenticated.ToHttpResult();

        // Write permissions (role/assignment/platform membership management) use fresh access
        // that bypasses the cache, so a permission just revoked is not still honored through a
        // remembered copy. Read permissions use the cached path for performance.
        var allowed = false;
        foreach (var permission in _permissions)
        {
            if (_authority.RequiresFreshAuthority(permission))
            {
                // D-153: fresh ambient union (tenant OR selected branch).
                // Tenant-scope Access/Tenant surfaces re-check tenant scope
                // in their services, so a branch grant cannot unlock them.
                allowed = await _access.HasFreshPermissionAsync(
                    permission, context.HttpContext.RequestAborted);
            }
            else
            {
                allowed = await _access.HasPermissionAsync(permission, context.HttpContext.RequestAborted);
            }
            if (!allowed && _branchGuard is not null
                && AccessScopePolicy.IsBranchAllowable(permission)
                && _scopeContext.Current is { Type: AccessScope.TenantType })
            {
                // D-153: a branch-only holder passes the endpoint filter when
                // they hold the permission in at least one assigned branch;
                // the service's resource-branch guard / list restriction is
                // the authoritative narrowing (tenant-wide surfaces re-check
                // tenant scope in their services and still deny).
                var branches = await _branchGuard.AuthorizedBranchIdsAsync(
                    permission, context.HttpContext.RequestAborted);
                allowed = branches is null || branches.Count > 0;
            }
            if (allowed) break;
        }

        if (!allowed)
            return AccessErrors.Denied.ToHttpResult();

        return await next(context);
    }
}
