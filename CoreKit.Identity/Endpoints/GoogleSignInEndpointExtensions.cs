using CoreKit.Identity.Models;
using CoreKit.Identity.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Endpoints;

/// <summary>
/// Google sign-in routes under /identity/auth/google (owner-approved
/// 2026-12-21). Start/callback are top-level GET redirects; CSRF
/// defence = single-use state PLUS the browser-correlation cookie
/// (HttpOnly, SameSite=Lax, hash bound into the pending record —
/// security review P1-1), and the link legs additionally require
/// the same signed-in session (dk_refresh cookie). Complete/link/
/// unlink are POST/DELETE requiring the existing X-Requested-With
/// CSRF header, link/unlink/status an authenticated tenant
/// session. Every route joins the identity-auth rate limit.
/// Disabled config or born-dark flag off answers 404 (status/
/// unlink excepted, see service). The Google FLOW routes
/// (start/callback/link, pending/complete when configured) require
/// the request host to be the central domain named by the
/// allowlisted RedirectUri — shop custom domains can never host
/// the Google flow. Status and unlink stay host/flag-ungated on
/// purpose (C-1): a linked owner signed in on a shop domain must
/// still reach Disconnect, and removing a credential must remain
/// possible during incident response. Off the central host status
/// reports Enabled=false (linked state only — no Connect offer, and
/// no client id ever leaves runtime-config off-host).
/// </summary>
internal static class GoogleSignInEndpointExtensions
{
    public const string PendingCookieName = "dk_google_pending";
    public const string PendingCookiePath = "/identity/auth/google";
    public const string CorrelationCookieName = "dk_google_corr";

    public static void Map(RouteGroupBuilder auth)
    {
        var google = auth.MapGroup("/google")
            .RequireRateLimiting(IdentityRateLimiting.AuthPolicy);

        google.MapGet("/start", async (
                string? intent, bool? rememberMe, string? returnTo,
                IGoogleSignInService service, HttpContext http,
                IOptions<GoogleSignInOptions> options,
                IOptions<IdentityCookieSessionOptions> cookieOptions,
                CancellationToken ct) =>
            {
                if (!IsCentralHost(http, options.Value))
                    return Results.NotFound();
                if (string.Equals(intent, "link", StringComparison.OrdinalIgnoreCase))
                {
                    // Resume is cookie+session bound, never a URL
                    // bearer state (P1-1).
                    var resumeUrl = await service.ResumeLinkAsync(
                        ReadCookie(http, CorrelationCookieName),
                        ReadRefreshCookie(http, cookieOptions.Value), ct);
                    return resumeUrl is null
                        ? Results.NotFound() : Results.Redirect(resumeUrl);
                }
                var start = await service.StartAsync(
                    intent, rememberMe ?? true, returnTo, ct);
                if (start is null)
                    return Results.NotFound();
                AppendCorrelationCookie(http, start.CorrelationToken, cookieOptions.Value);
                return Results.Redirect(start.AuthorizationUrl);
            })
            .AllowAnonymous();

        google.MapGet("/callback", async (
                string? code, string? state, string? error,
                IGoogleSignInService service, HttpContext http,
                IOptions<GoogleSignInOptions> options,
                IOptions<IdentityCookieSessionOptions> cookieOptions,
                CancellationToken ct) =>
            {
                if (!IsCentralHost(http, options.Value))
                    return Results.NotFound();
                var result = await service.CallbackAsync(
                    code, state, error,
                    ReadCookie(http, CorrelationCookieName),
                    ReadRefreshCookie(http, cookieOptions.Value), ct);
                // The correlation cookie has done its job once the
                // state was consumed; clear it on every consumed
                // outcome. On Failed it may be a binding mismatch
                // replayed into this browser — leave any in-flight
                // legitimate cookie alone (it expires in minutes).
                if (result.Outcome is not (GoogleCallbackOutcome.Failed
                        or GoogleCallbackOutcome.NotAvailable))
                    ClearCorrelationCookie(http, cookieOptions.Value);
                switch (result.Outcome)
                {
                    case GoogleCallbackOutcome.NotAvailable:
                        return Results.NotFound();
                    case GoogleCallbackOutcome.SignedIn:
                        // Existing session machinery: dk_refresh
                        // cookie only; the SPA boot probe on the
                        // return path refreshes into an access token.
                        RefreshCookieSession.Append(http, result.Session!, cookieOptions.Value);
                        return Results.Redirect("/google/return?returnTo="
                            + Uri.EscapeDataString(result.ReturnTo ?? "/app"));
                    case GoogleCallbackOutcome.NeedsMobile:
                        AppendPendingCookie(http, result.CompletionToken!, cookieOptions.Value);
                        return Results.Redirect("/google/complete");
                    case GoogleCallbackOutcome.ExistingAccount:
                        return Results.Redirect("/login?google=link-needed");
                    case GoogleCallbackOutcome.Linked:
                        // Sessions were revoked at link time.
                        RefreshCookieSession.Clear(http, cookieOptions.Value);
                        return Results.Redirect("/login?google=linked");
                    case GoogleCallbackOutcome.LinkConflict:
                        return Results.Redirect("/app/settings?google=link-failed");
                    case GoogleCallbackOutcome.Cancelled:
                        return Results.Redirect(result.Intent == "link"
                            ? "/app/settings?google=link-cancelled"
                            : (result.Intent == "register" ? "/register" : "/login")
                              + "?google=cancelled");
                    default:
                        return Results.Redirect(result.Intent == "link"
                            ? "/app/settings?google=link-failed"
                            : (result.Intent == "register" ? "/register" : "/login")
                              + "?google=failed");
                }
            })
            .AllowAnonymous();

        google.MapGet("/pending", async (
                IGoogleSignInService service, HttpContext http,
                IOptions<GoogleSignInOptions> options, CancellationToken ct) =>
            {
                if (!IsCentralHostWhenConfigured(http, options.Value))
                    return Common.IdentityResult
                        .Failure<GooglePendingDto>(IdentityErrors.GoogleNotAvailable)
                        .ToHttpResult();
                return (await service.GetPendingAsync(
                    ReadPendingCookie(http), ct)).ToHttpResult();
            })
            .AllowAnonymous();

        google.MapPost("/complete", async (
                GoogleCompleteRequest request, IGoogleSignInService service,
                HttpContext http, IOptions<IdentityCookieSessionOptions> cookieOptions,
                IOptions<GoogleSignInOptions> options, CancellationToken ct) =>
            {
                if (!IsCentralHostWhenConfigured(http, options.Value))
                    return Common.IdentityResult
                        .Failure<GoogleCompleteResponse>(IdentityErrors.GoogleNotAvailable)
                        .ToHttpResult();
                if (!RefreshCookieSession.HasCsrfHeader(http))
                    return Common.IdentityResult
                        .Failure<GoogleCompleteResponse>(IdentityErrors.CsrfCheckFailed)
                        .ToHttpResult();
                var result = await service.CompleteAsync(
                    ReadPendingCookie(http), request, ct);
                if (result.IsFailure)
                    return Common.IdentityResult
                        .Failure<GoogleCompleteResponse>(result.Error!).ToHttpResult();
                ClearPendingCookie(http, cookieOptions.Value);
                if (result.Value.Session is not null)
                    RefreshCookieSession.Append(http, result.Value.Session, cookieOptions.Value);
                return Results.Ok(result.Value.Response);
            })
            .AllowAnonymous();

        google.MapPost("/link", async (
                GoogleLinkRequest request, IGoogleSignInService service,
                HttpContext http, IOptions<GoogleSignInOptions> options,
                IOptions<IdentityCookieSessionOptions> cookieOptions,
                CancellationToken ct) =>
            {
                if (!IsCentralHost(http, options.Value))
                    return Common.IdentityResult
                        .Failure<GoogleLinkStartResponse>(IdentityErrors.GoogleNotAvailable)
                        .ToHttpResult();
                if (!RefreshCookieSession.HasCsrfHeader(http))
                    return Common.IdentityResult
                        .Failure<GoogleLinkStartResponse>(IdentityErrors.CsrfCheckFailed)
                        .ToHttpResult();
                var result = await service.StartLinkAsync(request, ct);
                if (result.IsFailure)
                    return Common.IdentityResult
                        .Failure<GoogleLinkStartResponse>(result.Error!).ToHttpResult();
                // Correlation cookie only — the body carries no
                // authorization URL and no state (P1-1).
                AppendCorrelationCookie(
                    http, result.Value.CorrelationToken, cookieOptions.Value);
                return Results.Ok(result.Value.Response);
            })
            .RequireAuthorization();

        google.MapDelete("/link", async (
                [FromBody] GoogleUnlinkRequest request, IGoogleSignInService service,
                HttpContext http, IOptions<IdentityCookieSessionOptions> cookieOptions,
                CancellationToken ct) =>
            {
                if (!RefreshCookieSession.HasCsrfHeader(http))
                    return Common.IdentityResult.Failure(IdentityErrors.CsrfCheckFailed)
                        .ToHttpResult();
                var result = await service.UnlinkAsync(request, ct);
                if (!result.IsSuccess)
                    return result.ToHttpResult();
                RefreshCookieSession.Clear(http, cookieOptions.Value);
                return Results.Ok(new { connected = false, sessionsRevoked = true });
            })
            .RequireAuthorization();

        google.MapGet("/status", async (
                IGoogleSignInService service, HttpContext http,
                IOptions<GoogleSignInOptions> options, CancellationToken ct) =>
            {
                // C-1: status answers on ANY host for the
                // authenticated caller — a linked owner on a shop
                // domain must reach Disconnect. Off the central
                // host (or unconfigured) Enabled is masked false:
                // linked state only, no Connect offer. The client
                // id is never in this payload; runtime-config keeps
                // enabled=false/clientId=null off-host.
                var result = await service.GetStatusAsync(ct);
                if (result.IsFailure)
                    return result.ToHttpResult();
                var status = IsCentralHostWhenConfigured(http, options.Value)
                    ? result.Value
                    : result.Value with { Enabled = false };
                return Common.IdentityResult.Success(status).ToHttpResult();
            })
            .RequireAuthorization();
    }

    /// <summary>The central-domain gate: the request host must be
    /// exactly the host of the operator-allowlisted RedirectUri
    /// (forwarded host only from configured trusted proxies, the
    /// existing pipeline rule). Unconfigured = no central host =
    /// refuse, which the 404 disabled shape already covers.</summary>
    private static bool IsCentralHost(HttpContext http, GoogleSignInOptions options)
    {
        if (!options.IsConfigured
            || !Uri.TryCreate(options.RedirectUri.Trim(), UriKind.Absolute, out var uri))
            return false;
        if (!string.Equals(http.Request.Host.Host, uri.Host, StringComparison.OrdinalIgnoreCase))
            return false;
        // An explicit non-default port must match the registered
        // redirect URI's port (localhost development clients).
        return http.Request.Host.Port is not { } port || port == uri.Port;
    }

    /// <summary>Central-host gate for the legs that must also
    /// work while Google is unconfigured (status/disconnect
    /// visibility): configured + wrong host refuses; unconfigured
    /// passes through to the service's own fail-closed answer.</summary>
    private static bool IsCentralHostWhenConfigured(
        HttpContext http, GoogleSignInOptions options)
        => !options.IsConfigured || IsCentralHost(http, options);

    private static string? ReadCookie(HttpContext http, string name)
        => http.Request.Cookies.TryGetValue(name, out var value)
            && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static string? ReadPendingCookie(HttpContext http)
        => ReadCookie(http, PendingCookieName);

    private static string? ReadRefreshCookie(
        HttpContext http, IdentityCookieSessionOptions options)
        => RefreshCookieSession.TryRead(http, options, out var token) ? token : null;

    /// <summary>The browser-correlation cookie (P1-1): HttpOnly,
    /// SameSite=Lax (sent on the top-level Google redirect back,
    /// withheld cross-site otherwise), path-scoped to the Google
    /// routes, minutes-lived like the pending record it binds.</summary>
    private static void AppendCorrelationCookie(
        HttpContext http, string token, IdentityCookieSessionOptions options)
    {
        http.Response.Cookies.Append(CorrelationCookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = options.CrossSite || options.RequireSecure,
            SameSite = SameSiteMode.Lax,
            Path = PendingCookiePath,
            IsEssential = true,
            MaxAge = TimeSpan.FromMinutes(10),
        });
    }

    private static void ClearCorrelationCookie(
        HttpContext http, IdentityCookieSessionOptions options)
    {
        http.Response.Cookies.Append(CorrelationCookieName, string.Empty, new CookieOptions
        {
            HttpOnly = true,
            Secure = options.CrossSite || options.RequireSecure,
            SameSite = SameSiteMode.Lax,
            Path = PendingCookiePath,
            IsEssential = true,
            Expires = DateTimeOffset.UnixEpoch,
            MaxAge = TimeSpan.Zero,
        });
    }

    private static void AppendPendingCookie(
        HttpContext http, string token, IdentityCookieSessionOptions options)
    {
        http.Response.Cookies.Append(PendingCookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = options.CrossSite || options.RequireSecure,
            SameSite = options.CrossSite ? SameSiteMode.None : SameSiteMode.Lax,
            Path = PendingCookiePath,
            IsEssential = true,
            MaxAge = TimeSpan.FromMinutes(30),
        });
    }

    private static void ClearPendingCookie(
        HttpContext http, IdentityCookieSessionOptions options)
    {
        http.Response.Cookies.Append(PendingCookieName, string.Empty, new CookieOptions
        {
            HttpOnly = true,
            Secure = options.CrossSite || options.RequireSecure,
            SameSite = options.CrossSite ? SameSiteMode.None : SameSiteMode.Lax,
            Path = PendingCookiePath,
            IsEssential = true,
            Expires = DateTimeOffset.UnixEpoch,
            MaxAge = TimeSpan.Zero,
        });
    }
}
