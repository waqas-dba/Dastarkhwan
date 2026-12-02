using CoreKit.Access.Abstractions;
using CoreKit.Access.Contracts;
using Microsoft.AspNetCore.Http;
using System.Security.Claims;

namespace CoreKit.Access.Services;

public sealed class ClaimsAccessScopeContext : IAccessScopeContext
{
    private readonly IHttpContextAccessor _accessor;

    public ClaimsAccessScopeContext(IHttpContextAccessor accessor) => _accessor = accessor;

    public AccessScope? Current
    {
        get
        {
            var user = _accessor.HttpContext?.User;
            if (user?.Identity?.IsAuthenticated != true)
                return null;

            // 1. TENANT-FIRST: Respect the tenant explicitly resolved and validated
            // by the TenantResolutionMiddleware. If the middleware verified membership
            // and set the tenant in HttpContext.Items, we operate in the tenant scope.
            var items = _accessor.HttpContext?.Items;
            if (items is not null &&
                items.TryGetValue(AccessScopeContextItemKeys.PlatformScope, out var platformValue) &&
                platformValue is true)
            {
                return AccessScope.ForPlatform(AccessScope.PlatformId);
            }

            if (items is not null &&
                items.TryGetValue(AccessScopeContextItemKeys.TenantId, out var value) &&
                value is Guid id && id != Guid.Empty)
            {
                return AccessScope.ForTenant(id);
            }

            // 2. PLATFORM FALLBACK: If no tenant was resolved by the middleware
            // (either no tenant claim, or path was excluded like /tenants/*),
            // and the user is a platform admin, they operate in the platform plane.
            if (user.HasClaim(CoreKitClaimTypes.PlatformAdmin, "true"))
            {
                return AccessScope.ForPlatform(AccessScope.PlatformId);
            }

            return null;
        }
    }
}
