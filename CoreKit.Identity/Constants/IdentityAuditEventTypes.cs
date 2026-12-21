namespace CoreKit.Identity.Constants;

/// <summary>
/// The closed vocabulary of persisted authentication events (SEC-4), in the same
/// dotted style as Access's audit actions. Event types are constants, never free
/// text, so forensic queries can rely on exact values.
/// </summary>
public static class IdentityAuditEventTypes
{
    /// <summary>A login completed and a session was issued.</summary>
    public const string LoginSucceeded = "identity.login_succeeded";

    /// <summary>
    /// A login did not complete: bad credentials (including an identifier that
    /// resolves to no account — then UserId is null), an inactive account, an
    /// unconfirmed email where confirmation is required, or a concurrent
    /// credential change that invalidated the attempt mid-flight.
    /// </summary>
    public const string LoginFailed = "identity.login_failed";

    /// <summary>A login attempt was refused because the account was already locked.</summary>
    public const string LoginLocked = "identity.login_locked";

    /// <summary>A failed attempt established the account's lockout (the counter reached the threshold).</summary>
    public const string LockoutTriggered = "identity.lockout_triggered";

    /// <summary>
    /// A password change was rejected: the current password did not match, or the
    /// account changed concurrently so the guarded update matched no row.
    /// </summary>
    public const string CredentialChangeRejected = "identity.credential_change_rejected";

    /// <summary>A password reset completed (the credential update committed).</summary>
    public const string PasswordResetCompleted = "identity.password_reset_completed";

    /// <summary>
    /// A revoked refresh token was replayed outside the rotation grace window and
    /// its whole token family was revoked — the theft signal of the auth system.
    /// </summary>
    public const string RefreshTokenReuseDetected = "identity.refresh_token_reuse_detected";

    public const string PlatformMfaEnrollmentStarted = "identity.platform_mfa_enrollment_started";
    public const string PlatformMfaEnrollmentConfirmed = "identity.platform_mfa_enrollment_confirmed";
    public const string PlatformMfaReset = "identity.platform_mfa_reset";
    public const string PlatformMfaLockoutTriggered = "identity.platform_mfa_lockout_triggered";

    /// <summary>A platform access token was revoked (logout).</summary>
    public const string PlatformTokenRevoked = "identity.platform_token_revoked";

    /// <summary>MFA enrollment was initiated with an enrollment token.</summary>
    public const string EnrollmentInitiated = "identity.platform_mfa_enrollment_initiated";

    /// <summary>MFA enrollment token expired before use.</summary>
    public const string EnrollmentTokenExpired = "identity.platform_mfa_enrollment_token_expired";

    /// <summary>MFA enrollment token was revoked by an administrator.</summary>
    public const string EnrollmentTokenRevoked = "identity.platform_mfa_enrollment_token_revoked";

    /// <summary>A user filed a self-service account deletion request and the
    /// account was deactivated (B-21(b), D-128).</summary>
    public const string AccountDeletionRequested = "identity.account_deletion_requested";

    /// <summary>A platform administrator executed a pending account deletion
    /// request and the user was deleted (B-21(b), D-128).</summary>
    public const string AccountDeletionExecuted = "identity.account_deletion_executed";

    // Audit A-12: platform user administration (actor in AttemptedIdentifier
    // as "actor:{id}", target as UserId).
    public const string AdminUserCreated = "identity.admin_user_created";
    public const string AdminUserUpdated = "identity.admin_user_updated";
    public const string AdminUserDeleted = "identity.admin_user_deleted";
    public const string AdminPasswordReset = "identity.admin_password_reset";
    public const string AccountDeletionCancelled = "identity.account_deletion_cancelled";

    // D-154 employee lifecycle (actor/tenant in AttemptedIdentifier,
    // never the activation token).
    public const string EmployeeAccountProvisioned = "identity.employee_account_provisioned";
    public const string EmployeeActivationReissued = "identity.employee_activation_reissued";
    public const string EmployeeAccountActivated = "identity.employee_account_activated";
    public const string EmployeeDetailsUpdated = "identity.employee_details_updated";

    /// <summary>B9 (UX-033): the account holder edited their own display
    /// name (tenant or platform profile). UserId is the account itself.</summary>
    public const string ProfileUpdated = "identity.profile_updated";

    // Google sign-in (owner-approved 2026-12-21). AttemptedIdentifier
    // is always null for these: the provider subject, codes, tokens
    // and full emails never enter the audit trail or logs.
    public const string GoogleLoginSucceeded = "identity.google_login_succeeded";
    public const string GoogleLoginFailed = "identity.google_login_failed";
    public const string GoogleRegistrationCompleted = "identity.google_registration_completed";
    public const string GoogleAccountLinked = "identity.google_account_linked";
    public const string GoogleAccountUnlinked = "identity.google_account_unlinked";
    /// <summary>Google identity collided with an existing account/link
    /// and was refused without merging (no-auto-link rule).</summary>
    public const string GoogleLinkConflict = "identity.google_link_conflict";
}
