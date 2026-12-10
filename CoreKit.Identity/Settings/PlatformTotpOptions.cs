namespace CoreKit.Identity.Settings;

/// <summary>
/// Platform TOTP (MFA) settings: the dedicated secret-protection key and the per-account
/// failed-code lockout. The encryption key is optional: when it is not configured, platform
/// TOTP secrets keep using the legacy JWT-derived key so existing enrollments keep working.
/// </summary>
public sealed class PlatformTotpOptions
{
    public const string SectionName = "Identity:PlatformTotp";

    /// <summary>
    /// Whether platform sign-in REQUIRES an enrolled authenticator (D-145,
    /// owner decision 2026-12-10: MFA is optional for platform admins).
    /// Default false: an admin who has not enrolled signs in with email +
    /// password alone. An admin who HAS enrolled always needs the code,
    /// whatever this flag says — enrollment is never silently weakened.
    /// Production configuration sets this true so a live deployment can
    /// demand enrollment before the first sign-in; Development leaves it
    /// false so local testing needs no authenticator app.
    /// </summary>
    public bool RequireMfa { get; set; }

    /// <summary>
    /// Base64-encoded 32-byte AES key used to protect newly stored platform TOTP secrets
    /// (stored with a "v2." envelope prefix). Supply it via environment variable or a secrets
    /// manager (Identity__PlatformTotp__EncryptionKey); never commit a real value.
    /// </summary>
    public string? EncryptionKey { get; set; }

    /// <summary>Consecutive failed TOTP codes that lock platform MFA for the account. Mirrors the password lockout default.</summary>
    public int FailedAttemptThreshold { get; set; } = 5;

    /// <summary>How long a platform MFA lockout lasts, in minutes. Mirrors the password lockout default.</summary>
    public int LockoutMinutes { get; set; } = 15;

    /// <summary>
    /// How long an admin-issued MFA enrollment token stays valid, in hours.
    /// Mirrors the email verification token lifetime default (24h): long enough
    /// for the member to complete enrollment, short enough that a leaked token
    /// is not a standing credential.
    /// </summary>
    public int EnrollmentTokenHours { get; set; } = 24;
}
