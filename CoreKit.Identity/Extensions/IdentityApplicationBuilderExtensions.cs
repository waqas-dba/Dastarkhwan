
using Microsoft.AspNetCore.Builder;

namespace CoreKit.Identity.Extensions;



public static class IdentityApplicationBuilderExtensions
{
    /// <summary>
    /// Adds Identity's authentication and authorization middleware in the right order.
    ///
    /// Rate limiting is intentionally NOT included here: it must run after <c>UseTenant()</c>
    /// so tenant-scoped rate-limit policies can read <see cref="CoreKit.Tenant.Abstractions.ICurrentTenant"/>.
    /// Call <c>app.UseRateLimiter()</c> explicitly after <c>app.UseTenant()</c> in Program.cs.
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
