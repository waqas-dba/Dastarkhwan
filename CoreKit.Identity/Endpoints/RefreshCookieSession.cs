using CoreKit.Identity.Models;
using CoreKit.Identity.Settings;
using Microsoft.AspNetCore.Http;

namespace CoreKit.Identity.Endpoints;

/// <summary>
/// The wire shape of the refresh cookies (Option A, D-1xx; platform
/// cookie + remember-me modes added by T5, 2026-12-13). One place owns
/// the names, paths, flags and the CSRF header rule so login, refresh
/// and logout can never drift apart — a logout that clears with
/// different attributes than login set would silently fail to clear in
/// browsers.
///
/// Tenant: dk_refresh, Path=/identity/auth. Platform:
/// dk_platform_refresh, Path=/platform/auth — a separate name and path
/// so the two sessions never collide or cross-send. Both are HttpOnly,
/// SameSite=Lax, Secure per Identity:CookieSession:RequireSecure and
/// IsEssential. A persistent (remembered) family sets Expires + Max-Age
/// to the refresh-token expiry; a session-only family sets NEITHER, so
/// the browser discards the cookie when it closes while the server-side
/// token still expires/revokes as usual.
///
/// CSRF posture: a cookie is read ONLY by its surface's refresh and
/// logout endpoints (tenant refresh/logout also keep the body-token
/// back-compat leg, which wins as the revocation/rotation source when
/// present; platform refresh is cookie-only). SameSite=Lax already
/// stops cross-site POSTs from sending the cookie in modern browsers;
/// on top of that, a cookie-sourced token is accepted only with the
/// <c>X-Requested-With: XMLHttpRequest</c> header — and on logout the
/// header is required whenever the cookie is present at all, body
/// token or not, so a garbage body token cannot bypass the check and
/// still get the cookie cleared (REV-D-01). A cross-site HTML
/// form cannot set custom headers, and a fetch that sets one triggers
/// a CORS preflight the API does not grant — so a forged cross-site
/// request cannot use the cookie even where SameSite is not enforced.
/// If cookies ever authenticate API calls directly, this is NOT enough:
/// that change would need a real antiforgery token (double-submit or
/// synchronizer) validated on every cookie-authenticated mutation,
/// plus a CORS/origin policy review.
/// </summary>
internal static class RefreshCookieSession
{
    public const string CookieName = "dk_refresh";

    /// <summary>Scoped to the auth group so the cookie is sent nowhere else.</summary>
    public const string CookiePath = "/identity/auth";

    public const string PlatformCookieName = "dk_platform_refresh";

    /// <summary>Scoped to the platform auth group so the cookie is sent nowhere else.</summary>
    public const string PlatformCookiePath = "/platform/auth";

    public const string CsrfHeaderName = "X-Requested-With";
    public const string CsrfHeaderValue = "XMLHttpRequest";

    /// <summary>Sets (or rotates) the tenant cookie from a successful login/refresh response,
    /// in the family's remember-me mode.</summary>
    public static void Append(HttpContext http, LoginResponse response, IdentityCookieSessionOptions options)
    {
        if (!options.Enabled)
            return;

        http.Response.Cookies.Append(CookieName, response.RefreshToken,
            BuildOptions(options, CookiePath, response.RefreshTokenExpiresAt, response.RefreshPersistent));
    }

    /// <summary>Clears the tenant cookie: empty value, already expired, same attributes it was set with.</summary>
    public static void Clear(HttpContext http, IdentityCookieSessionOptions options)
        => ClearCore(http, options, CookieName, CookiePath);

    /// <summary>Reads the tenant cookie's refresh token, when the flow is enabled and the cookie is present.</summary>
    public static bool TryRead(HttpContext http, IdentityCookieSessionOptions options, out string token)
        => TryReadCore(http, options, CookieName, out token);

    /// <summary>Sets (or rotates) the platform cookie from a successful platform
    /// login/refresh response, in the family's remember-me mode. A response
    /// with no refresh family (absent rememberMe) sets nothing.</summary>
    public static void AppendPlatform(HttpContext http, PlatformAuthResponse response, IdentityCookieSessionOptions options)
    {
        if (!options.Enabled || string.IsNullOrWhiteSpace(response.RefreshToken)
            || response.RefreshTokenExpiresAt is not { } expiresAt)
            return;

        http.Response.Cookies.Append(PlatformCookieName, response.RefreshToken,
            BuildOptions(options, PlatformCookiePath, expiresAt, response.RefreshPersistent));
    }

    /// <summary>Clears the platform cookie: empty value, already expired, same attributes it was set with.</summary>
    public static void ClearPlatform(HttpContext http, IdentityCookieSessionOptions options)
        => ClearCore(http, options, PlatformCookieName, PlatformCookiePath);

    /// <summary>Reads the platform cookie's refresh token, when the flow is enabled and the cookie is present.</summary>
    public static bool TryReadPlatform(HttpContext http, IdentityCookieSessionOptions options, out string token)
        => TryReadCore(http, options, PlatformCookieName, out token);

    /// <summary>The custom-header CSRF check required for cookie-sourced tokens.</summary>
    public static bool HasCsrfHeader(HttpContext http)
        => http.Request.Headers.TryGetValue(CsrfHeaderName, out var values)
           && values.Any(v => string.Equals(v, CsrfHeaderValue, StringComparison.OrdinalIgnoreCase));

    private static void ClearCore(
        HttpContext http, IdentityCookieSessionOptions options, string name, string path)
    {
        if (!options.Enabled)
            return;

        http.Response.Cookies.Append(name, string.Empty, new CookieOptions
        {
            HttpOnly = true,
            Secure = options.CrossSite || options.RequireSecure,
            SameSite = options.CrossSite ? SameSiteMode.None : SameSiteMode.Lax,
            Path = path,
            IsEssential = true,
            Expires = DateTimeOffset.UnixEpoch,
            MaxAge = TimeSpan.Zero,
        });
    }

    private static bool TryReadCore(
        HttpContext http, IdentityCookieSessionOptions options, string name, out string token)
    {
        token = string.Empty;
        if (!options.Enabled)
            return false;
        if (!http.Request.Cookies.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
            return false;
        token = value;
        return true;
    }

    private static CookieOptions BuildOptions(
        IdentityCookieSessionOptions options, string path, DateTime refreshTokenExpiresAt, bool persistent)
    {
        var cookie = new CookieOptions
        {
            HttpOnly = true,
            // CrossSite (split-origin dev) requires Secure with
            // SameSite=None or browsers drop the cookie entirely.
            Secure = options.CrossSite || options.RequireSecure,
            SameSite = options.CrossSite ? SameSiteMode.None : SameSiteMode.Lax,
            Path = path,
            IsEssential = true,
        };

        // Persistent mode only: Expires + Max-Age at the refresh-token
        // expiry. Session mode leaves both unset — that absence is the
        // whole mechanism, so it must never be "helpfully" defaulted.
        if (persistent)
        {
            var expires = AsUtc(refreshTokenExpiresAt);
            var maxAge = expires - DateTimeOffset.UtcNow;
            cookie.Expires = expires;
            cookie.MaxAge = maxAge < TimeSpan.Zero ? TimeSpan.Zero : maxAge;
        }

        return cookie;
    }

    private static DateTimeOffset AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => new DateTimeOffset(value),
        DateTimeKind.Local => new DateTimeOffset(value).ToUniversalTime(),
        _ => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)),
    };
}
