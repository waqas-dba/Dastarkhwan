using CoreKit.Access.Abstractions;
using CoreKit.Access.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace CoreKit.Access.Rls;

public sealed class RlsMiddleware
{
    private readonly RequestDelegate _next;
    public RlsMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext http, RlsContext rls, IOptions<AccessOptions> options)
    {
        var claimType = options.Value.UserIdClaimType;
        var userId = http.User?.Identity?.IsAuthenticated == true
            ? TryParse(http.User.FindFirst(claimType)?.Value)
            : null;
        var isAdmin = http.User?.Identity?.IsAuthenticated == true
            && http.User.HasClaim("platform_admin", "true");
        var tenantId = http.Items.TryGetValue(AccessScopeContextItemKeys.TenantId, out var t) && t is Guid g
            ? g : (Guid?)null;

        using (rls.Enter(userId, tenantId, isAdmin))
        {
            await _next(http);
        }
    }

    private static Guid? TryParse(string? value)
        => Guid.TryParse(value, out var id) && id != Guid.Empty ? id : null;
}
