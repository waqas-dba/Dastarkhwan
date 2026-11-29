using Microsoft.AspNetCore.Http;

namespace CoreKit.Access.Rls;

public sealed class RlsMiddleware
{
    private readonly RequestDelegate _next;
    public RlsMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext http, RlsContext rls)
    {
        var userId = TryParse(http.User?.FindFirst("sub")?.Value);
        var isAdmin = http.User?.HasClaim("platform_admin", "true") == true;
        var tenantId = http.Items.TryGetValue("tenant_id", out var t) && t is Guid g
            ? g : (Guid?)null;

        using (rls.Enter(userId, tenantId, isAdmin))
        {
            await _next(http);
        }
    }

    private static Guid? TryParse(string? value)
        => Guid.TryParse(value, out var id) && id != Guid.Empty ? id : null;
}
