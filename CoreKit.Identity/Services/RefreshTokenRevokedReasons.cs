namespace CoreKit.Identity.Services;

/// <summary>Standardized reasons for revoking a refresh token.</summary>
public static class RefreshTokenRevokedReasons
{
    public const string Rotated = "rotated";
    public const string ReplayDetected = "replay_detected";
    public const string Logout = "logout";
    public const string PasswordChanged = "password_changed";
    public const string AdminPasswordChange = "admin_password_change";
    public const string UserDeactivated = "user_deactivated";
    public const string EmailNotConfirmed = "email_not_confirmed";
    public const string MfaReset = "mfa_reset";
    public const string MfaEnrolled = "mfa_enrolled";
    /// <summary>Google link/unlink credential change: every family revoked.</summary>
    public const string GoogleLinkChanged = "google_link_changed";

    /// <summary>Operator incident response: every live refresh family
    /// revoked alongside a JWT signing-key rotation (DEPLOYMENT.md §9).
    /// Refresh tokens are opaque DB-stored hashes, so key rotation
    /// alone does not evict sessions — this revocation is the eviction.
    /// Written by the runbook SQL today; kept in the vocabulary so the
    /// value is a named constant, not an ad-hoc string.</summary>
    public const string IncidentRotation = "incident_rotation";
}
