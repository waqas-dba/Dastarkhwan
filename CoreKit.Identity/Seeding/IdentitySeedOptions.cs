namespace CoreKit.Identity.Seeding;

/// <summary>
/// Controls the optional first-run administrator seeder.
///
/// Security contract:
/// - <c>Enabled</c> must be <c>true</c> for seeding to run. It defaults to <c>false</c>.
/// - <b>Never set Enabled:true in appsettings.Production.json</b>.
///   Gate it via an environment variable (<c>Identity__Seed__Enabled=true</c>) or user-secrets
///   only during the initial deployment, then immediately revoke it.
/// - AdminPassword must be supplied via user-secrets or an env-var, never in source-controlled JSON.
/// </summary>
public sealed class IdentitySeedOptions
{
    public const string SectionName = "Identity:Seed";

    /// <summary>
    /// Whether the seed step is active. Defaults to <c>false</c>.
    /// The application will not create the initial admin account unless this is explicitly <c>true</c>.
    /// </summary>
    public bool Enabled { get; set; } = false;

    public string? AdminEmail { get; set; }

    public string? AdminMobile { get; set; }

    public string? AdminPassword { get; set; }

    public string? AdminDisplayName { get; set; } = "Administrator";

    /// <summary>
    /// One-time MFA enrollment authorization for the first platform
    /// administrator (Phase 2 Lane C, closing the production bootstrap
    /// deadlock): the operator generates a high-entropy token
    /// (<c>openssl rand -base64 32</c>), supplies it ONLY through the
    /// environment (<c>Identity__Seed__MfaEnrollmentToken</c>) for the
    /// seed ceremony, and keeps the raw value to complete
    /// <c>POST /platform/auth/mfa/setup-with-token</c> (password + token)
    /// followed by enrollment confirmation. The seeder stores only its
    /// SHA-256 hash (the house stored-token standard, D-102) with the
    /// usual enrollment-token expiry; the raw value is never persisted
    /// or logged. REQUIRED whenever
    /// <c>Identity:PlatformTotp:RequireMfa</c> is on — without it the
    /// first admin could neither sign in (MFA not enrolled) nor enroll
    /// (enrollment needs a session or another admin), so the seeder
    /// refuses to create a half-provisioned administrator. Remove it
    /// with the other seed variables immediately after the ceremony:
    /// it is single-use, expires, and the seed path itself self-disables
    /// once any platform member exists.
    /// </summary>
    public string? MfaEnrollmentToken { get; set; }
    /// </summary>

    /// <summary>
    /// AUTH-PL-04: the seeded administrator's password is a bootstrap
    /// secret (it travelled through env vars / deployment notes), so by
    /// default the account is created with MustChangePassword=true: the
    /// first sign-in must rotate it (tenant login → change-password)
    /// before the account can use the platform surface. Setting this
    /// false is for throwaway test harnesses only.
    /// </summary>
    public bool MustChangePassword { get; set; } = true;
}