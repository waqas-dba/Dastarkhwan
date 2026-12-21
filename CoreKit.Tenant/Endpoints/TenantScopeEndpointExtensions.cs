using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Common;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Persistence;
using CoreKit.Tenant.Resolution;
using CoreKit.Tenant.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CoreKit.Tenant.Endpoints;

/// <summary>
/// Endpoint filters that put a request into the scope of one shop when the shop is named by the
/// route (for example /tenants/{tenantId}/settings) or by the access token (for /tenants/current).
///
/// Why this exists: /tenants is in Tenant:Resolution:ExcludedPathPrefixes, so the resolution
/// middleware never runs there. Without a filter like this, no shop scope is set on those routes,
/// the permission check falls back to "platform" scope, and a shop owner is rejected.
///
/// Put the filter BEFORE RequireAccess / RequireAccessPermission on the same endpoint or group:
///     .ScopeToRouteTenant("tenantId").RequireAccessPermission(...)
/// </summary>
public static class TenantScopeEndpointExtensions
{
    /// <summary>
    /// Scopes the request to the shop whose id is in the named route value. Platform administrators
    /// act in platform scope (so downstream Access checks evaluate their platform-level permissions,
    /// while <see cref="ICurrentTenant"/> carries the route tenant id). Everyone else must be an
    /// active member of an active shop, otherwise the request is rejected with 403.
    /// </summary>
    public static TBuilder ScopeToRouteTenant<TBuilder>(this TBuilder builder, string routeKey = "tenantId")
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);
        return builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (!Guid.TryParse(http.Request.RouteValues[routeKey]?.ToString(), out var tenantId) || tenantId == Guid.Empty)
                return TenantErrors.Validation($"The route value '{routeKey}' must be a valid shop id.").ToHttpResult();

            var error = await TenantRouteScope.ApplyAsync(http, tenantId, skipForPlatformAdmin: true, http.RequestAborted);
            return error is null ? await next(context) : error.ToHttpResult();
        });
    }

    /// <summary>
    /// Scopes the request to the shop named by the tenant claim in the access token (the user's
    /// current shop). Used by /tenants/current.
    /// </summary>
    public static TBuilder ScopeToClaimTenant<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
        => builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var claimType = http.RequestServices.GetRequiredService<IOptions<TenantOptions>>().Value.Resolution.ClaimType;
            if (!Guid.TryParse(http.User.FindFirst(claimType)?.Value, out var tenantId) || tenantId == Guid.Empty)
                return TenantErrors.TenantRequired.ToHttpResult();

            var error = await TenantRouteScope.ApplyAsync(http, tenantId, skipForPlatformAdmin: false, http.RequestAborted);
            return error is null ? await next(context) : error.ToHttpResult();
        });
}

internal static class TenantRouteScope
{
    public static async Task<TenantError?> ApplyAsync(
        HttpContext http, Guid tenantId, bool skipForPlatformAdmin, CancellationToken ct)
    {
        var services = http.RequestServices;
        var actor = services.GetRequiredService<ITenantActor>();

        if (http.User.Identity?.IsAuthenticated != true || actor.UserId is not { } userId || userId == Guid.Empty)
            return TenantErrors.NotAuthenticated;

        var tenantSetter = services.GetRequiredService<ITenantContextSetter>();
        var current = services.GetRequiredService<ICurrentTenant>();
        if (current.IsResolved && current.Id != tenantId)
            return TenantErrors.Mismatch;

        // The membership lookups below run as "system" (RLS plan §5, the
        // RlsMiddleware precedent): TENANT_Members is a policy table and the
        // tenant GUC is only published at the END of this method, once
        // membership is proven — under the RLS interceptors the lookups
        // would otherwise see zero rows and refuse every genuine member.
        // IRlsSystemScope is registered unconditionally (null only in partial compositions).
        using var systemScope = services
            .GetService<CoreKit.Access.Contracts.IRlsSystemScope>()?.EnterSystem();

        // One generic message for "no such shop" and "not your shop" so shop ids cannot be probed.
        var notAMember = TenantErrors.Forbidden("You are not a member of this tenant.");

        // Always verify the tenant exists (to prevent probing shop ids).
        var info = await services.GetRequiredService<ITenantInfoProvider>().GetByIdAsync(tenantId, ct);
        if (info is null)
            return notAMember;

        // Platform administrators act in platform scope so downstream Access checks evaluate their
        // platform-level permissions (e.g. Both + platformAdministratorGrant reads), while
        // ICurrentTenant still carries the route tenant id. Removing TenantContextItemKeys.TenantId
        // prevents ClaimsAccessScopeContext from forcing tenant scope where a non-member platform
        // admin would resolve EffectiveAccess.None.
        if (skipForPlatformAdmin && await actor.IsPlatformAdminAsync(ct))
        {
            tenantSetter.Set(tenantId);
            http.Items.Remove(TenantContextItemKeys.TenantId);
            return null;
        }

        // Non-platform-admins must be active members of an active shop.
        if (info.Status != TenantStatus.Active)
        {
            var membership = await services.GetRequiredService<ITenantMemberRepository>().FindAsync(tenantId, userId, ct);
            return membership is null ? notAMember : TenantErrors.ForStatus(info.Status);
        }

        var member = await services.GetRequiredService<ITenantMembershipReader>().FindAsync(tenantId, userId, ct);
        if (member is null)
            return notAMember;

        tenantSetter.Set(tenantId);
        http.Items[TenantContextItemKeys.TenantId] = tenantId;
        return null;
    }
}
