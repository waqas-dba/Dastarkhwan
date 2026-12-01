
using Microsoft.AspNetCore.Builder;

namespace CoreKit.Identity.Extensions;



public static class IdentityApplicationBuilderExtensions
{
    /// <summary>
    /// Adds Identity's authentication and authorization middleware in the right order.
    ///
    /// Rate limiting is intentionally NOT included here: it must run after any host scope/tenant
    /// resolution middleware if rate-limit policies depend on resolved request scope.
    /// Call <c>app.UseRateLimiter()</c> explicitly in Program.cs.
    /// </summary>
    public static IApplicationBuilder UseIdentity(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.UseAuthentication();
        // UseRateLimiter is NOT called here — moved to Program.cs after UseTenant().
        app.UseAuthorization();

        return app;
    }
}
