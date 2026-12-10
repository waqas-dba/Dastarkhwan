namespace CoreKit.Identity.Settings;

/// <summary>
/// The HttpOnly refresh-cookie session (frontend planning package §17.1
/// Option A, completion-program decision D-1xx). When enabled, the tenant
/// auth endpoints ADDITIONALLY carry the refresh token in an HttpOnly
/// cookie so the SPA never has to store it in web storage; the existing
/// JSON body is unchanged, so bearer clients keep working exactly as
/// before. The cookie is consumed ONLY by the refresh/logout endpoints —
/// it never authenticates an API call directly (access tokens stay
/// bearer, in memory on the client).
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
}
