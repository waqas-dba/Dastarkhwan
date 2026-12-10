using CoreKit.Identity.Models;
using CoreKit.Identity.Settings;
using Microsoft.AspNetCore.Http;

namespace CoreKit.Identity.Endpoints;

/// <summary>
/// The wire shape of the refresh cookie (Option A, D-1xx). One place owns
/// the name, path, flags and the CSRF header rule so login, refresh and
/// logout can never drift apart — a logout that clears with different
/// attributes than login set would silently fail to clear in browsers.
///
/// CSRF posture: the cookie is read ONLY by POST /identity/auth/refresh
/// and POST /identity/auth/logout, and only when the request body carries
/// no refresh token. SameSite=Lax already stops cross-site POSTs from
/// sending the cookie in modern browsers; on top of that, a cookie-sourced
/// token is accepted only with the <c>X-Requested-With: XMLHttpRequest</c>
/// header. A cross-site HTML form cannot set custom headers, and a fetch
/// that sets one triggers a CORS preflight the API does not grant — so a
/// forged cross-site request cannot use the cookie even where SameSite
/// is not enforced. If cookies ever authenticate API calls directly, this
/// is NOT enough: that change would need a real antiforgery token
/// (double-submit or synchronizer) validated on every cookie-authenticated
/// mutation, plus a CORS/origin policy review.
/// </summary>
internal static class RefreshCookieSession
{
    public const string CookieName = "dk_refresh";

    /// <summary>Scoped to the auth group so the cookie is sent nowhere else.</summary>
    public const string CookiePath = "/identity/auth";

    public const string CsrfHeaderName = "X-Requested-With";
    public const string CsrfHeaderValue = "XMLHttpRequest";

    /// <summary>Sets (or rotates) the cookie from a successful login/refresh response.</summary>
    public static void Append(HttpContext http, LoginResponse response, IdentityCookieSessionOptions options)
    {
        if (!options.Enabled)
            return;

        var expires = AsUtc(response.RefreshTokenExpiresAt);
        var maxAge = expires - DateTimeOffset.UtcNow;
        if (maxAge < TimeSpan.Zero)
            maxAge = TimeSpan.Zero;

        http.Response.Cookies.Append(CookieName, response.RefreshToken, BuildOptions(options, expires, maxAge));
    }

    /// <summary>Clears the cookie: empty value, already expired, same attributes it was set with.</summary>
    public static void Clear(HttpContext http, IdentityCookieSessionOptions options)
    {
        if (!options.Enabled)
            return;

        http.Response.Cookies.Append(CookieName, string.Empty,
            BuildOptions(options, DateTimeOffset.UnixEpoch, TimeSpan.Zero));
    }

    /// <summary>Reads the cookie's refresh token, when the flow is enabled and the cookie is present.</summary>
    public static bool TryRead(HttpContext http, IdentityCookieSessionOptions options, out string token)
    {
        token = string.Empty;
        if (!options.Enabled)
            return false;
        if (!http.Request.Cookies.TryGetValue(CookieName, out var value) || string.IsNullOrWhiteSpace(value))
            return false;
        token = value;
        return true;
    }

    /// <summary>The custom-header CSRF check required for cookie-sourced tokens.</summary>
    public static bool HasCsrfHeader(HttpContext http)
        => http.Request.Headers.TryGetValue(CsrfHeaderName, out var values)
           && values.Any(v => string.Equals(v, CsrfHeaderValue, StringComparison.OrdinalIgnoreCase));

    private static CookieOptions BuildOptions(
        IdentityCookieSessionOptions options, DateTimeOffset expires, TimeSpan maxAge) => new()
    {
        HttpOnly = true,
        Secure = options.RequireSecure,
        SameSite = SameSiteMode.Lax,
        Path = CookiePath,
        IsEssential = true,
        Expires = expires,
        MaxAge = maxAge,
    };

    private static DateTimeOffset AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => new DateTimeOffset(value),
        DateTimeKind.Local => new DateTimeOffset(value).ToUniversalTime(),
        _ => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)),
    };
}
