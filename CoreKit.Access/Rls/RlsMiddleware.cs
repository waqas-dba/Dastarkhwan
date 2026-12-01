using CoreKit.Access.Abstractions;
using CoreKit.Access.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace CoreKit.Access.Rls;

public sealed class RlsMiddleware
{
    // Same permission the Tenant module uses to mean "platform administrator" (TenantPermissionNames.Platform).
    private const string PlatformAdminPermission = "tenants.platform";

    private readonly RequestDelegate _next;
    public RlsMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(
        HttpContext http, RlsContext rls, IOptions<AccessOptions> options, IPermissionChecker permissions)
    {
        var authenticated = http.User?.Identity?.IsAuthenticated == true;
        var claimType = options.Value.UserIdClaimType;

        var userId = authenticated ? TryParse(http.User!.FindFirst(claimType)?.Value) : null;

        // The token claim is only a hint. Confirm with the database (cached and invalidated when an
        // admin is revoked). The lookup runs as "system" so the policies it is about to set up cannot
        // block it.
        var isAdmin = false;
        if (authenticated && http.User!.HasClaim("platform_admin", "true"))
        {
            using (rls.EnterSystem())
                isAdmin = await permissions.HasPlatformPermissionAsync(PlatformAdminPermission, http.RequestAborted);
        }

        var tenantId = http.Items.TryGetValue(AccessScopeContextItemKeys.TenantId, out var t) && t is Guid g
            ? g
            : (Guid?)null;

        using (rls.Enter(userId, tenantId, isAdmin))
        {
            await _next(http);
        }
    }

    private static Guid? TryParse(string? value)
        => Guid.TryParse(value, out var id) && id != Guid.Empty ? id : null;
}
