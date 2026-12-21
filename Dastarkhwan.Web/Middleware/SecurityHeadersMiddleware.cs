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
        // Geolocation is (self) since 2026-12-16: the dine-in guest page
        // (same origin) asks the phone for its fix under a branch's
        // verification policy; no cross-origin embed may.
        context.Response.Headers["Permissions-Policy"] =
            "camera=(), microphone=(), geolocation=(self), payment=()";

        // Cross-Origin resource isolation headers for future hardening (safe defaults for a JSON API).
        context.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";

        // E-03/A-18: the JSON API keeps the deny-all policy; an HTML
        // navigation (the same-origin SPA shell / share-preview document)
        // gets a shell policy that lets the SPA actually run — self
        // scripts/styles/images/fonts, data: images (QR/branding previews),
        // blob: workers if the bundler emits them, and connect-src self
        // plus https/wss for the API origin the SPA is configured with.
        // Framing stays denied everywhere.
        var accept = context.Request.Headers.Accept.ToString();
        var isHtmlNavigation = HttpMethods.IsGet(context.Request.Method)
            && accept.Contains("text/html", StringComparison.OrdinalIgnoreCase)
            && !context.Request.Headers.ContainsKey("X-Requested-With");
        // CTO-09: ONE shell CSP truth, byte-identical in Caddy
        // (deploy/caddy/Caddyfile static handles) and the FE meta tag
        // (vite.config.ts, minus frame-ancestors which meta cannot
        // express). Captcha hosts are included unconditionally: the
        // provider is runtime-configured (off/turnstile/hcaptcha/
        // recaptcha) and a shell CSP missing them silently breaks
        // sign-in when captcha is enabled. Verify with
        // scripts/check-header-parity.sh after any edit.
        context.Response.Headers["Content-Security-Policy"] = isHtmlNavigation
            ? "default-src 'self'; script-src 'self' https://challenges.cloudflare.com https://js.hcaptcha.com https://www.google.com https://www.gstatic.com; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob: https:; font-src 'self' data:; connect-src 'self' https: wss:; frame-src https://challenges.cloudflare.com https://*.hcaptcha.com https://www.google.com; worker-src 'self' blob:; object-src 'none'; frame-ancestors 'none'; base-uri 'self'; form-action 'self' https://accounts.google.com"
            : "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";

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
