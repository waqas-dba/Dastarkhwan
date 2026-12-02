using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Dastarkhwan.Web.Middleware;

/// <summary>
/// Adds defence-in-depth security response headers to every HTTP response.
///
/// These headers are a last line of defence; they complement — not replace — proper
/// input validation, output encoding, CORS policy and CSP rules.
///
/// Registered in Program.cs with <c>app.UseSecurityHeaders()</c>.
/// </summary>
public sealed class SecurityHeadersMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<SecurityHeadersMiddleware> _logger;

    public SecurityHeadersMiddleware(RequestDelegate next, ILogger<SecurityHeadersMiddleware> logger)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _logger = logger;
    }

    public Task InvokeAsync(HttpContext context)
    {
        // Prevent MIME-type sniffing. Browsers must honour the declared Content-Type.
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";

        // Prevent the page being embedded in an iframe by default (clickjacking protection).
        // Upgrade to ALLOW-FROM / SAMEORIGIN if the product needs embedded views.
        context.Response.Headers["X-Frame-Options"] = "DENY";

        // Instructs browsers to send only origin (not full URL) on cross-origin navigations.
        context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";

        // The legacy XSS auditor caused more security issues than it solved; disable it explicitly.
        context.Response.Headers["X-XSS-Protection"] = "0";

        // Permit-Policy: explicitly deny dangerous browser features this API does not use.
        context.Response.Headers["Permissions-Policy"] =
            "camera=(), microphone=(), geolocation=(), payment=()";

        // Cross-Origin resource isolation headers for future hardening (safe defaults for a JSON API).
        context.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";

        // This host serves a JSON API only (no HTML), so a deny-all policy is correct:
        // nothing may load or embed resources, and pages cannot be framed.
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";

        // Token- and credential-bearing responses must never be stored by a browser or an
        // intermediary. Set via OnStarting so error responses carry the headers too.
        if (context.Request.Path.StartsWithSegments("/identity/auth") ||
            context.Request.Path.StartsWithSegments("/platform/auth"))
        {
            context.Response.OnStarting(static state =>
            {
                var response = ((HttpContext)state).Response;
                response.Headers["Cache-Control"] = "no-store";
                response.Headers["Pragma"] = "no-cache";
                return Task.CompletedTask;
            }, context);
        }

        return _next(context);
    }
}

/// <summary>Extension method to register <see cref="SecurityHeadersMiddleware"/>.</summary>
public static class SecurityHeadersMiddlewareExtensions
{
    /// <summary>
    /// Adds HTTP security response headers to every response.
    /// Register this early in the pipeline — before exception handlers that may also emit responses.
    /// </summary>
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<SecurityHeadersMiddleware>();
    }
}
