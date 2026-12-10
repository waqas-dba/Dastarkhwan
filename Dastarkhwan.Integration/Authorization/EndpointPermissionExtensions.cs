using CoreKit.Access.Endpoints;
using CoreKit.Tenant.Constants;
using Microsoft.AspNetCore.Builder;

namespace Dastarkhwan.Integration.Authorization;

/// <summary>
/// Protects a Tenant endpoint with an Access permission, evaluated in the current tenant scope.
/// This is a thin wrapper over Access's <see cref="AccessEndpointFilterExtensions.RequireAccess"/> so the
/// platform has exactly one endpoint-authorization filter implementation.
/// </summary>
public static class EndpointPermissionExtensions
{
    public static TBuilder RequireAccessPermission<TBuilder>(this TBuilder builder, string permission)
        where TBuilder : IEndpointConventionBuilder
        => builder.RequireAccess(permission);

    /// <summary>Any-of variant (D-146A): at least one of the named permissions
    /// authorizes the endpoint — e.g. tables.view or store.view on table reads.</summary>
    public static TBuilder RequireAccessPermissionAny<TBuilder>(this TBuilder builder, params string[] permissions)
        where TBuilder : IEndpointConventionBuilder
        => builder.RequireAccessAny(permissions);
}