using System.Net.Http.Headers;
using CoreKit.Identity.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace CoreKit.Identity.Security;

/// <summary>The validated Google identity. Subject is the account
/// key; email/name are attributes. No Google access/refresh token
/// is ever retained (discarded at exchange, no offline access).</summary>
public sealed record GoogleIdentity(
    string Subject, string Email, bool EmailVerified, string? HostedDomain, string? Name);

/// <summary>
/// The Google OIDC seam. The Microsoft.AspNetCore.Authentication.
/// OpenIdConnect handler package is not in the offline NuGet cache,
/// so the flow runs on the already-referenced IdentityModel stack
/// (design §4.1 fallback): ConfigurationManager discovery + JWKS
/// caching/rollover, JsonWebTokenHandler validation. JWT
/// validation is never hand-rolled and Google's tokeninfo endpoint
/// is never called.
/// </summary>
public interface IGoogleOidcClient
{
    /// <summary>Builds the Google authorization URL (code flow,
    /// PKCE S256, scopes openid email profile only).</summary>
    string BuildAuthorizationUrl(string state, string nonce, string codeChallenge);

    /// <summary>Exchanges the code (client secret + PKCE verifier)
    /// and validates the ID token end to end. Null on ANY failure —
    /// callers answer one plain failure, never provider detail.</summary>
    Task<GoogleIdentity?> ExchangeCodeAsync(
        string code, string codeVerifier, string expectedNonceHash, CancellationToken ct = default);
}

public sealed class GoogleOidcClient : IGoogleOidcClient
{
    private readonly GoogleSignInOptions _options;
    private readonly Func<HttpClient> _http;
    private readonly ILogger<GoogleOidcClient> _logger;
    private readonly Func<CancellationToken, Task<OpenIdConnectConfiguration>> _configuration;
    private readonly Func<CancellationToken, Task<OpenIdConnectConfiguration>>? _refreshConfiguration;
    private readonly ConfigurationManager<OpenIdConnectConfiguration>? _manager;

    public GoogleOidcClient(
        IOptions<GoogleSignInOptions> options,
        IHttpClientFactory httpClientFactory,
        ILogger<GoogleOidcClient> logger)
        : this(options.Value,
            () => httpClientFactory.CreateClient(nameof(GoogleOidcClient)), logger, null)
    {
        // Discovery + JWKS retrieval/caching/refresh (incl. unknown
        // kid rollover) is IdentityModel's ConfigurationManager —
        // the same machinery the ASP.NET Core OIDC handler uses.
        _manager = new ConfigurationManager<OpenIdConnectConfiguration>(
            GoogleSignInOptions.Authority + "/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever { RequireHttps = true });
    }

    /// <summary>Test seam: a fake discovery document + JWKS and a
    /// stub token endpoint, no network. The refresh delegate
    /// stands in for ConfigurationManager.RequestRefresh() +
    /// re-fetch on unknown kid.</summary>
    internal GoogleOidcClient(
        GoogleSignInOptions options,
        Func<HttpClient> http,
        ILogger<GoogleOidcClient> logger,
        Func<CancellationToken, Task<OpenIdConnectConfiguration>>? configuration,
        Func<CancellationToken, Task<OpenIdConnectConfiguration>>? refreshConfiguration = null)
    {
        _options = options;
        _http = http;
        _logger = logger;
        _configuration = configuration
            ?? (ct => _manager!.GetConfigurationAsync(ct));
        _refreshConfiguration = refreshConfiguration;
    }

    /// <summary>Force one discovery/JWKS refresh (unknown-kid
    /// rollover, security review P2-1 — the ASP.NET Core OIDC
    /// handler pattern). Null when no refresh is possible.</summary>
    private async Task<OpenIdConnectConfiguration?> RefreshConfigurationAsync(
        CancellationToken ct)
    {
        if (_refreshConfiguration is not null)
            return await _refreshConfiguration(ct);
        if (_manager is null)
            return null;
        _manager.RequestRefresh();
        return await _manager.GetConfigurationAsync(ct);
    }

    private static bool HasUnknownKid(
        string idToken, OpenIdConnectConfiguration configuration)
    {
        try
        {
            var kid = new JsonWebToken(idToken).Kid;
            return string.IsNullOrEmpty(kid)
                || configuration.SigningKeys.All(k =>
                    !string.Equals(k.KeyId, kid, StringComparison.Ordinal));
        }
        catch (Exception)
        {
            return false; // unparseable: validation below refuses it
        }
    }

    public string BuildAuthorizationUrl(string state, string nonce, string codeChallenge)
    {
        // Fixed Google authorization endpoint (discovery-advertised
        // value); every parameter is server-generated or config.
        var query = new Dictionary<string, string>
        {
            ["client_id"] = _options.ClientId.Trim(),
            ["redirect_uri"] = _options.RedirectUri.Trim(),
            ["response_type"] = "code",
            ["scope"] = "openid email profile",
            ["state"] = state,
            ["nonce"] = nonce,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            // No access_type=offline: no Google refresh token, ever.
            ["prompt"] = "select_account",
        };
        return "https://accounts.google.com/o/oauth2/v2/auth?"
            + string.Join("&", query.Select(kv =>
                Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
    }

    public async Task<GoogleIdentity?> ExchangeCodeAsync(
        string code, string codeVerifier, string expectedNonceHash, CancellationToken ct = default)
    {
        try
        {
            var configuration = await _configuration(ct);
            if (string.IsNullOrWhiteSpace(configuration.TokenEndpoint))
                return null;

            using var request = new HttpRequestMessage(HttpMethod.Post, configuration.TokenEndpoint);
            // OAuth token request form (RFC 6749 §4.1.3 + PKCE).
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("code", code),
                new KeyValuePair<string, string>("client_id", _options.ClientId.Trim()),
                new KeyValuePair<string, string>("client_secret", _options.ClientSecret),
                new KeyValuePair<string, string>("redirect_uri", _options.RedirectUri.Trim()),
                new KeyValuePair<string, string>("grant_type", "authorization_code"),
                new KeyValuePair<string, string>("code_verifier", codeVerifier),
            });
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _http().SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                // Status only: the body can echo request detail and
                // must never reach logs.
                _logger.LogWarning(
                    "Google token exchange refused with status {Status}.", (int)response.StatusCode);
                return null;
            }

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(ct));
            if (!document.RootElement.TryGetProperty("id_token", out var idTokenElement)
                || idTokenElement.GetString() is not { Length: > 0 } idToken)
                return null;

            // The access token in the same payload is deliberately
            // never read, stored or logged.
            // Unknown kid = probable Google key rollover: refresh
            // discovery/JWKS once and validate against the fresh
            // keys instead of failing closed until the automatic
            // refresh window (P2-1). Still fail-closed after that.
            if (HasUnknownKid(idToken, configuration)
                && await RefreshConfigurationAsync(ct) is { } refreshed)
                configuration = refreshed;
            return await GoogleIdTokenValidator.ValidateAsync(
                idToken, configuration, _options.ClientId.Trim(), expectedNonceHash);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fail closed on discovery/JWKS/network/parse errors.
            _logger.LogWarning(
                "Google token exchange failed ({ErrorKind}).", ex.GetType().Name);
            return null;
        }
    }
}

/// <summary>
/// ID-token validation checklist (design §4.2): RS256 signature
/// against discovery JWKS, iss exactly Google's two spellings, aud
/// exactly our client id, lifetime with small skew, nonce matching
/// the single-use stored hash, sub present (≤255 ASCII) as the key.
/// </summary>
public static class GoogleIdTokenValidator
{
    // JsonWebToken.GetClaim throws when the claim is absent
    // (hd/name are optional) — read through Claims instead.
    private static string? ClaimValue(JsonWebToken token, string type)
        => token.Claims.FirstOrDefault(c => c.Type == type)?.Value;

    public static async Task<GoogleIdentity?> ValidateAsync(
        string idToken,
        OpenIdConnectConfiguration configuration,
        string clientId,
        string expectedNonceHash)
    {
        var handler = new JsonWebTokenHandler { MapInboundClaims = false };
        var result = await handler.ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = new[] { "https://accounts.google.com", "accounts.google.com" },
            ValidateAudience = true,
            ValidAudience = clientId,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = configuration.SigningKeys,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidAlgorithms = new[] { SecurityAlgorithms.RsaSha256 },
            ClockSkew = TimeSpan.FromMinutes(2),
        });
        if (!result.IsValid || result.SecurityToken is not JsonWebToken token)
            return null;

        var subject = token.Subject;
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 255
            || subject.Any(c => c > 0x7F))
            return null;

        // Nonce replay protection: the claim must hash to the
        // single-use value issued at /start (constant-time compare).
        var nonce = ClaimValue(token, "nonce");
        if (string.IsNullOrEmpty(nonce)
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(OpaqueToken.Hash(nonce)),
                Encoding.UTF8.GetBytes(expectedNonceHash)))
            return null;

        var email = ClaimValue(token, "email")?.Trim();
        if (string.IsNullOrWhiteSpace(email) || email.Length > 320 || !email.Contains('@'))
            return null;

        var emailVerified = string.Equals(
            ClaimValue(token, "email_verified"), "true", StringComparison.OrdinalIgnoreCase);
        var hostedDomain = ClaimValue(token, "hd")?.Trim();
        var name = ClaimValue(token, "name")?.Trim();

        return new GoogleIdentity(
            subject,
            email,
            emailVerified,
            string.IsNullOrWhiteSpace(hostedDomain) ? null : hostedDomain,
            string.IsNullOrWhiteSpace(name) ? null : name[..Math.Min(name.Length, 200)]);
    }
}

/// <summary>Pure Google sign-in rules, unit-tested directly.</summary>
public static class GoogleSignInRules
{
    /// <summary>
    /// Email-trust option A (owner-approved): Google verification
    /// counts as house EmailConfirmed only when email_verified is
    /// true AND the address is @gmail.com or carries a Workspace
    /// hd claim. Third-party emails on Google accounts can be
    /// stale even when verified, so those get Dastarkhwan's own
    /// confirmation email instead.
    /// </summary>
    public static bool IsEmailAuthoritative(GoogleIdentity identity)
    {
        if (!identity.EmailVerified)
            return false;
        // Exact parsing (P2-5): one '@', a non-empty local part,
        // and the domain either exactly gmail.com or exactly the
        // hd claim. A mismatched/multi-'@' shape is never
        // authoritative, however Google minted it.
        var email = identity.Email.Trim();
        var at = email.IndexOf('@');
        if (at <= 0 || at != email.LastIndexOf('@') || at == email.Length - 1)
            return false;
        var domain = email[(at + 1)..];
        if (string.Equals(domain, "gmail.com", StringComparison.OrdinalIgnoreCase))
            return true;
        return identity.HostedDomain is { } hd
            && string.Equals(hd.Trim(), domain, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Mirror of the frontend safeTenantReturnTo allowlist: only
    /// local paths under /app, /onboarding or /change-password.
    /// Anything else (absolute URLs, protocol-relative, backslash
    /// tricks) falls back to null — never an open redirect.
    /// </summary>
    public static string? SafeReturnTo(string? returnTo)
    {
        if (string.IsNullOrWhiteSpace(returnTo))
            return null;
        var value = returnTo.Trim();
        if (value.Length > 512 || value.Contains('\\') || value.Contains("://")
            || !value.StartsWith('/') || value.StartsWith("//")
            || HasDotSegment(value))
            return null;
        foreach (var prefix in new[] { "/app", "/onboarding", "/change-password" })
        {
            if (value == prefix
                || value.StartsWith(prefix + "/", StringComparison.Ordinal)
                || value.StartsWith(prefix + "?", StringComparison.Ordinal))
                return value;
        }
        return null;
    }

    /// <summary>Port of the FE hasDotSegment (session.ts): raw or
    /// encoded (incl. double-encoded and %2f-joined) '.'/'..'
    /// path segments can walk an allowlisted-looking path out of
    /// its root once a router/server normalizes it
    /// (/app/../platform, /app/%2e%2e/platform). Malformed
    /// encoding is never a legitimate destination.</summary>
    private static bool HasDotSegment(string value)
    {
        var path = value.Split('?', '#')[0];
        foreach (var rawSegment in path.Split('/'))
        {
            var segment = rawSegment;
            for (var round = 0; round < 3; round++)
            {
                // Uri.UnescapeDataString tolerates malformed '%'
                // escapes; decodeURIComponent (FE) throws on them.
                for (var i = 0; i < segment.Length; i++)
                {
                    if (segment[i] == '%'
                        && (i + 2 >= segment.Length
                            || !Uri.IsHexDigit(segment[i + 1])
                            || !Uri.IsHexDigit(segment[i + 2])))
                        return true;
                }
                string decoded;
                try
                {
                    decoded = Uri.UnescapeDataString(segment);
                }
                catch (UriFormatException)
                {
                    return true;
                }
                if (decoded == segment)
                    break;
                segment = decoded;
            }
            if (segment.Contains('\\'))
                return true;
            foreach (var part in segment.Split('/'))
            {
                if (part is "." or "..")
                    return true;
            }
        }
        return false;
    }

    /// <summary>PKCE S256 challenge for a verifier.</summary>
    public static string CodeChallenge(string verifier)
        => WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));
}
