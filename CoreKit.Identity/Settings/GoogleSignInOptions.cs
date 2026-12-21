using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Settings;

/// <summary>
/// "Continue with Google" for business (tenant) accounts only
/// (owner-approved 2026-12-21). Server-side OpenID Connect
/// authorization-code + PKCE (S256) redirect on the one central
/// Dastarkhwan domain, ending in the existing session issuer — no
/// second token system, no platform/customer surface, no per-shop
/// domains (Google redirect URIs are exact-match, no wildcards).
///
/// Custody follows the centralized config/secrets standard:
/// ClientId is public (served via GET /runtime-config only while
/// enabled), ClientSecret is a secret (User Secrets locally,
/// protected env or the Identity__Google__ClientSecretFile secret
/// file on the VPS), RedirectUri is operator-allowlisted and never
/// client-supplied. Disabled (the default) = endpoints answer 404
/// and the button is absent; enabled-but-partial refuses startup
/// naming the missing keys only, never values. The born-dark
/// identity.google_sign_in feature flag is the second gate: config
/// AND flag must both pass server-side.
/// </summary>
public sealed class GoogleSignInOptions
{
    public const string SectionName = "Identity:Google";

    /// <summary>The one registered callback path. RedirectUri must end
    /// with exactly this path, so the Google Console entry, the
    /// config value and the mapped route cannot drift apart.</summary>
    public const string CallbackPath = "/identity/auth/google/callback";

    /// <summary>Google's OIDC authority. Fixed in code, never
    /// config: pointing sign-in at another issuer is a code-reviewed
    /// decision, not an operator knob.</summary>
    public const string Authority = "https://accounts.google.com";

    public bool Enabled { get; set; }

    /// <summary>Public OAuth client id (Web application type).</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>OAuth client secret. Secret custody only.</summary>
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>Exact redirect URI registered in Google Cloud
    /// Console, e.g. https://&lt;central-domain&gt;/identity/auth/google/callback
    /// (http only for a localhost development client).</summary>
    public string RedirectUri { get; set; } = string.Empty;

    /// <summary>True only when enabled with a complete, well-formed
    /// configuration. Startup validation refuses the enabled-partial
    /// shape, so at runtime this is simply Enabled; the full check
    /// stays as defence in depth for hand-built options.</summary>
    public bool IsConfigured => Enabled && Validate(this) is null;

    /// <summary>Startup validation. Returns a message naming the
    /// offending KEYS only (never values), or null when acceptable.
    /// Disabled accepts leftover blank/partial values (the feature
    /// is off and hidden); enabled requires the complete triple.</summary>
    public static string? Validate(GoogleSignInOptions o)
    {
        if (!o.Enabled)
            return null;

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ClientId)) missing.Add("Identity:Google:ClientId");
        if (string.IsNullOrWhiteSpace(o.ClientSecret)) missing.Add("Identity:Google:ClientSecret");
        if (string.IsNullOrWhiteSpace(o.RedirectUri)) missing.Add("Identity:Google:RedirectUri");
        if (missing.Count > 0)
            return "Identity:Google:Enabled is true but " + string.Join(", ", missing)
                + " is missing. Google sign-in needs the complete client id, client secret "
                + "and redirect URI, or Enabled=false.";

        if (!Uri.TryCreate(o.RedirectUri.Trim(), UriKind.Absolute, out var uri)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !string.Equals(uri.AbsolutePath, CallbackPath, StringComparison.Ordinal))
            return "Identity:Google:RedirectUri must be an absolute URI ending in "
                + CallbackPath + " with no query, fragment or userinfo.";

        var isLocalhost = uri.Host is "localhost" or "127.0.0.1" or "::1";
        if (uri.Scheme != Uri.UriSchemeHttps && !(isLocalhost && uri.Scheme == Uri.UriSchemeHttp))
            return "Identity:Google:RedirectUri must use https (http is allowed only for a "
                + "localhost development client).";

        return null;
    }
}

/// <summary>ValidateOnStart leg: the failure message names exactly
/// the missing/invalid KEYS (never values).</summary>
public sealed class GoogleSignInOptionsValidator : IValidateOptions<GoogleSignInOptions>
{
    public ValidateOptionsResult Validate(string? name, GoogleSignInOptions options)
        => GoogleSignInOptions.Validate(options) is { } error
            ? ValidateOptionsResult.Fail(error)
            : ValidateOptionsResult.Success;
}
