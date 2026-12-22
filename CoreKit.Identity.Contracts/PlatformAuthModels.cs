using System.Text.Json.Serialization;

namespace CoreKit.Identity.Models;

/// <summary>
/// Platform sign-in / MFA request. RememberMe (T5, 2026-12-13) is
/// honoured on POST /platform/auth/login and POST /platform/auth/mfa/confirm
/// (AUTH-BE-02): absent/null keeps the historic behaviour exactly (access
/// token only, no refresh cookie); true issues a persistent
/// dk_platform_refresh cookie and false a session-only one. MFA setup
/// ignores it and never issues a cookie.
/// </summary>
public sealed record PlatformAuthRequest(
    string Email, string Password, string? Code = null, string? CaptchaToken = null,
    bool? RememberMe = null);

public sealed record PlatformAuthResponse(string? AccessToken, DateTime? ExpiresAt, string? EnrollmentUri = null)
{
    /// <summary>Audit A-01 (T5): the platform refresh token travels ONLY
    /// in the HttpOnly dk_platform_refresh cookie, never in a JSON body.
    /// Server-internal issuance fields, excluded from serialization;
    /// null when no refresh family was issued (absent rememberMe).</summary>
    [JsonIgnore]
    public string? RefreshToken { get; init; }

    [JsonIgnore]
    public DateTime? RefreshTokenExpiresAt { get; init; }

    /// <summary>Server-internal (T5): the platform refresh family's
    /// persistence mode, for the cookie layer. Never serialized.</summary>
    [JsonIgnore]
    public bool RefreshPersistent { get; init; } = true;

    /// <summary>MFA enrollment only (defect D, master auth 2026-12-22):
    /// the base32 TOTP secret as an explicit manual-entry key, so the
    /// setup screen can show/copy it for authenticator apps that cannot
    /// scan the QR (EnrollmentUri) without parsing the secret back out
    /// of the URI. Same secret, same one-time disclosure moment as
    /// EnrollmentUri; null on every other response. Never logged.</summary>
    public string? ManualEntryKey { get; init; }
}

/// <summary>
/// MFA setup with an admin-issued enrollment token: the member's normal
/// platform credentials plus the raw single-use token they were given.
/// </summary>
public sealed record PlatformMfaSetupWithTokenRequest(PlatformAuthRequest Auth, string EnrollmentToken);
