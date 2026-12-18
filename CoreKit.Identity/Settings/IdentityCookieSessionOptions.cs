namespace CoreKit.Identity.Settings;

/// <summary>
/// The HttpOnly refresh-cookie session (frontend planning package §17.1
/// Option A, completion-program decision D-1xx; FA-SEC-08). When enabled,
/// the refresh token travels ONLY in the HttpOnly cookie — login/refresh
/// JSON bodies carry the access token and user, never a refreshToken
/// field (LoginResponse/PlatformAuthResponse exclude it from
/// serialization unconditionally), so the SPA never sees or stores it.
/// The cookie is consumed ONLY by the refresh/logout endpoints — it never
/// authenticates an API call directly (access tokens stay bearer, in
/// memory on the client). Disabling this therefore means access-token-only
/// sessions: no refresh token reaches the client by any channel and the
/// session cannot be refreshed — it is NOT a return to body tokens.
/// </summary>
public sealed class IdentityCookieSessionOptions
{
    public const string SectionName = "Identity:CookieSession";

    /// <summary>Master gate for the cookie flow. Default on for the tenant web flow.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Whether the cookie carries the Secure flag. Default true; a host may
    /// set it false ONLY in Development so local http testing works
    /// (appsettings.Development.json does exactly that). Browsers refuse a
    /// Secure cookie over plain http, so without the dev override the flow
    /// would silently never persist locally.
    /// </summary>
    public bool RequireSecure { get; set; } = true;

    /// <summary>
    /// Cross-site cookie mode for split-origin development (owner live
    /// failure 2026-12-15): the SPA on http://localhost:5173 calling
    /// https://localhost:5000 directly (VITE_API_BASE_URL set) is
    /// cross-site, so a SameSite=Lax refresh cookie is withheld on the
    /// refresh POST and remember-me dies with 401. When true the cookie
    /// is SameSite=None + Secure (browsers require Secure with None;
    /// localhost is a trustworthy origin so it persists locally).
    /// Default false; only appsettings.Development.json enables it.
    /// Production stays Lax — the CSRF custom-header rule and the CORS
    /// origin allowlist guard the cookie in both modes.
    /// </summary>
    public bool CrossSite { get; set; }
}
