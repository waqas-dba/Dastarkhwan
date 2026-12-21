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

    /// <summary>
    /// Authorizes against the fixed platform scope, even when the caller owns a tenant.
    /// FA-DB-01 must-fix: once the SPECIFIC platform permission passes, the
    /// handler runs in RLS system scope (plus the platform-scope item).
    /// Platform services are cross-tenant by design (subscriptions incl.
    /// money corrections, tenants, orders erasure/support, access/staff,
    /// identity users, operations), while the app.platform_scope GUC leg
    /// admits only platform-plane SELECTs on the Access tables — without
    /// system scope a limited staff member (e.g. subscriptions-manage
    /// only, not a DB-confirmed administrator) could pass authorization
    /// yet see/write zero tenant rows under FORCE RLS. The permission
    /// check itself still runs first, outside any established scope, and
    /// a failed check enters nothing.
    ///
    /// FA-DB-01 residual, precisely: EnterSystem() is the FULL system leg
    /// (app.is_system admits every policied table), so for the duration of
    /// one handler a limited staffer's authorized code runs with broader
    /// RLS reach than their one permission names. Narrowing that leg per
    /// permission would need a new GUC leg in every policy (77 tables)
    /// plus per-handler table allowlists — a migration program, not a
    /// filter change — so it is NOT done here. What this guard does
    /// enforce: system scope is reachable only through a SPECIFIC named
    /// permission (validated below at map time: non-empty, dotted, no
    /// wildcard/whitespace — an empty or "*" permission can never be the
    /// key), DB-checked for this caller in platform scope before scope
    /// is entered, and removed when the handler returns. Every platform
    /// endpoint names its own permission (subscriptions/tenants/orders
    /// erasure/support/access/staff/identity-users/operations); the only
    /// permission-free platform surface is the membership-confirmed self
    /// read, which never enters system scope. Service-layer guards and
    /// per-module audit remain the containment inside the handler.
    /// </summary>
    public static TBuilder RequirePlatformScopePermission<TBuilder>(this TBuilder builder, string permission)
        where TBuilder : IEndpointConventionBuilder
    {
        ValidateSpecificPlatformPermission(permission);
        return builder.AddEndpointFilterFactory((factoryContext, next) => context =>
        {
            var filter = ActivatorUtilities.CreateInstance<RequirePlatformScopePermissionFilter>(
                context.HttpContext.RequestServices, permission);
            return filter.InvokeAsync(context, next);
        });
    }

    /// <summary>
    /// Any-of variant of <see cref="RequirePlatformScopePermission{TBuilder}"/>:
    /// the caller must hold at least ONE of the named specific platform
    /// permissions (each validated exactly like the single-permission
    /// form). Used where a read serves two platform surfaces — e.g.
    /// the known-entitlement-key registry feeds both subscription
    /// plan design and feature-flag administration. System scope is
    /// entered only after one named permission passes, same as the
    /// single form; a caller holding none enters nothing.
    /// </summary>
    public static TBuilder RequirePlatformScopePermissionAny<TBuilder>(
        this TBuilder builder, params string[] permissions)
        where TBuilder : IEndpointConventionBuilder
    {
        if (permissions.Length == 0)
            throw new ArgumentException(
                "Platform scope requires at least one specific dotted permission name.",
                nameof(permissions));
        foreach (var permission in permissions)
            ValidateSpecificPlatformPermission(permission);
        return builder.AddEndpointFilterFactory((factoryContext, next) => context =>
        {
            // Cast to object so the array arrives as ONE constructor
            // argument (the RequireAccessAny covariance trap).
            var filter = ActivatorUtilities.CreateInstance<RequirePlatformScopePermissionFilter>(
                context.HttpContext.RequestServices, (object)permissions);
            return filter.InvokeAsync(context, next);
        });
    }

    /// <summary>FA-DB-01: the permission that unlocks system scope must be
    /// one specific named permission. Rejects empty/whitespace, wildcards
    /// and undotted names at map time (startup), so a future endpoint
    /// cannot accidentally gate EnterSystem() behind "any platform
    /// member" spelled as "" or "*".</summary>
    internal static void ValidateSpecificPlatformPermission(string permission)
    {
        if (string.IsNullOrWhiteSpace(permission)
            || permission != permission.Trim()
            || permission.Contains('*')
            || permission.Any(char.IsWhiteSpace)
            || !permission.Contains('.')
            || permission.StartsWith('.')
            || permission.EndsWith('.'))
            throw new ArgumentException(
                $"Platform scope requires one specific dotted permission name, got '{permission}'.",
                nameof(permission));
    }

    /// <summary>
    /// FA-DB-01 check-then-scope for platform endpoints that need platform
    /// scope but no specific permission (the self read,
    /// GET /platform/access/me): the caller's own platform membership is
    /// confirmed against the database first, and only then is platform
    /// scope established. A non-member/revoked caller never establishes
    /// scope and receives the empty self-access shape (IsMember=false),
    /// preserving the /me contract. This replaces the retired
    /// UsePlatformScope, which established scope before any check ran.
    /// </summary>
    public static TBuilder RequirePlatformMembership<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
        => builder.AddEndpointFilterFactory((factoryContext, next) => context =>
        {
            var filter = ActivatorUtilities.CreateInstance<RequirePlatformMembershipFilter>(
                context.HttpContext.RequestServices);
            return filter.InvokeAsync(context, next);
        });

    internal static async ValueTask<object?> WithPlatformScopeAsync(
        HttpContext http, EndpointFilterDelegate next, EndpointFilterInvocationContext context,
        IRlsSystemScope? rls = null)
    {
        var items = http.Items;
        var hadPrevious = items.TryGetValue(AccessScopeContextItemKeys.PlatformScope, out var previous);
        items[AccessScopeContextItemKeys.PlatformScope] = true;
        // Non-null only from RequirePlatformScopePermissionFilter, i.e.
        // after a specific platform permission passed (FA-DB-01 must-fix
        // above). The membership-only self read passes null and stays on
        // the narrower platform_scope SELECT leg. Null only when RLS is
        // unregistered (partial composition) = no-op.
        using var system = rls?.EnterSystem();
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

/// <summary>Checks platform authority explicitly and establishes platform scope for the endpoint call.</summary>
internal sealed class RequirePlatformScopePermissionFilter : IEndpointFilter
{
    private readonly string[] _permissions;
    private readonly AccessGuard _guard;
    private readonly IRlsSystemScope? _rls;

    public RequirePlatformScopePermissionFilter(
        string permission, AccessGuard guard, IRlsSystemScope? rls = null)
        : this(new[] { permission }, guard, rls)
    {
    }

    public RequirePlatformScopePermissionFilter(
        string[] permissions, AccessGuard guard, IRlsSystemScope? rls = null)
    {
        // Defense in depth: same specific-permission rule as the map-time
        // guard, for direct construction.
        if (permissions.Length == 0)
            throw new ArgumentException(
                "Platform scope requires at least one specific dotted permission name.",
                nameof(permissions));
        foreach (var permission in permissions)
            AccessEndpointFilterExtensions.ValidateSpecificPlatformPermission(permission);
        _permissions = permissions;
        _guard = guard;
        _rls = rls;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        // The platform-scope item is established only AFTER the guard authorizes (audit
        // F-06, D-081): while the check runs, scope resolution must still see the
        // pre-authorization state, or any Access query the check triggers would take the
        // platform branch — privilege asserted before it is proven. The guard itself
        // needs no item: it passes the platform scope explicitly. A failed check
        // therefore never establishes platform scope at all.
        // Any-of: the first passing named permission authorizes; if
        // none passes, the last refusal is the answer (403 shape is
        // identical per permission) and no scope is entered.
        AccessResult<AccessCall>? result = null;
        foreach (var permission in _permissions)
        {
            result = await _guard.RequirePlatformScopePermissionAsync(
                permission, context.HttpContext.RequestAborted);
            if (!result.IsFailure) break;
        }
        if (result!.IsFailure)
            return result.Error!.ToHttpResult();

        // Specific permission proven: the platform service behind this
        // endpoint is cross-tenant by design, so it enters system scope
        // for the handler (FA-DB-01 must-fix). Stacked filters (staff
        // creation) nest harmlessly; each restores the previous state.
        return await AccessEndpointFilterExtensions.WithPlatformScopeAsync(
            context.HttpContext, next, context, _rls);
    }
}

/// <summary>FA-DB-01: establishes platform scope only after the caller's
/// own platform membership is DB-confirmed; non-members get the empty
/// self-access result and no scope is ever established for them.</summary>
internal sealed class RequirePlatformMembershipFilter : IEndpointFilter
{
    private readonly AccessGuard _guard;

    public RequirePlatformMembershipFilter(AccessGuard guard) => _guard = guard;

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (!await _guard.IsPlatformMemberAsync(context.HttpContext.RequestAborted))
            return AccessResult.Success(EffectiveAccess.None).ToHttpResult();
        return await AccessEndpointFilterExtensions.WithPlatformScopeAsync(
            context.HttpContext, next, context);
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
