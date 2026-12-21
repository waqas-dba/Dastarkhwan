
namespace CoreKit.Identity.Common;

public static class IdentityErrors   
{
    public static readonly IdentityError InvalidCredentials = new(
        IdentityErrorKind.Unauthorized, "auth.invalid_credentials", "The email or password is incorrect.");

    /// <summary>
    /// Platform sign-in with a CORRECT password for a platform member who
    /// has not enrolled in MFA while Identity:PlatformTotp:RequireMfa is
    /// on (B8). Machine-readable so the client can route straight to
    /// authenticator setup instead of showing a generic credential
    /// failure. Safe to distinguish: it is only reachable after password
    /// authentication AND platform membership have both been proven, so
    /// it reveals nothing to an unauthenticated caller (no enumeration);
    /// every earlier failure still answers InvalidCredentials.
    /// </summary>
    public static readonly IdentityError MfaEnrollmentRequired = new(
        IdentityErrorKind.Forbidden, "auth.mfa_enrollment_required",
        "Authenticator setup is required before platform sign-in. Please set up your authenticator app first.");

    /// <summary>
    /// REV-C-01/C-06: platform sign-in/refresh/MFA-confirm with a CORRECT
    /// password (or a valid platform family) for an account still flagged
    /// MustChangePassword — e.g. the freshly seeded sole administrator.
    /// Machine-readable so the client routes to tenant-login →
    /// change-password instead of looping on a generic credential failure.
    /// Safe to distinguish for the same reason as
    /// <see cref="MfaEnrollmentRequired"/>: only reachable after password
    /// authentication AND platform membership (or a valid platform family)
    /// have been proven. No session/cookie is issued with this refusal.
    /// </summary>
    public static readonly IdentityError MustChangePassword = new(
        IdentityErrorKind.Forbidden, "auth.must_change_password",
        "You must change your password before using the platform. Please sign in and change your password first.");

    public static readonly IdentityError InvalidRefreshToken = new(
        IdentityErrorKind.Unauthorized, "auth.invalid_refresh_token", "The refresh token is not valid. Please sign in again.");

    /// <summary>
    /// AUTH-BE-01: the presented refresh token was rotated moments ago by a
    /// concurrent request (two tabs, a retried request) and is still inside
    /// the reuse-grace window. 409, NOT 401: the session family is alive,
    /// so the client must retry with the rotated cookie instead of
    /// clearing the session. Beyond the grace window the same presentation
    /// is replay and answers InvalidRefreshToken with the family revoked.
    /// </summary>
    public static readonly IdentityError RefreshConcurrent = new(
        IdentityErrorKind.Conflict, "auth.refresh_concurrent",
        "This session was refreshed by another request. Please retry.");

    public static readonly IdentityError NotAuthenticated = new(
        IdentityErrorKind.Unauthorized, "auth.not_authenticated", "You are not signed in.");

    /// <summary>
    /// A cookie-sourced refresh/logout request arrived without the required
    /// X-Requested-With header (Option A CSRF guard, D-1xx). 403: the request
    /// was understood and refused on policy, not on credentials.
    /// </summary>
    public static readonly IdentityError CsrfCheckFailed = new(
        IdentityErrorKind.Forbidden, "auth.csrf_check_failed", "The request is missing a required header.");

    // 400, not 401: a clients treats 401 as "your session ended", which is not what happened here.
    public static readonly IdentityError WrongCurrentPassword = new(
        IdentityErrorKind.Validation, "auth.wrong_current_password", "The current password is incorrect.");

    public static IdentityError Validation(string message)
        => new(IdentityErrorKind.Validation, "validation.failed", message);

    /// <summary>OB-09: validation failure from a FluentValidation result —
    /// Message stays the first error (existing clients/tests unchanged),
    /// every failure also rides as a field error for one-round-trip forms.</summary>
    public static IdentityError Validation(FluentValidation.Results.ValidationResult validation)
        => new(IdentityErrorKind.Validation, "validation.failed",
            validation.Errors[0].ErrorMessage,
            FieldErrors: validation.Errors
                .Select(e => new IdentityFieldError(JsonFieldPath(e.PropertyName), e.ErrorMessage))
                .Distinct().Take(50).ToArray());

    private static string JsonFieldPath(string? propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName)) return "";
        var parts = propertyName.Split('.');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var bracket = part.IndexOf('[');
            var head = bracket >= 0 ? part[..bracket] : part;
            var tail = bracket >= 0 ? part[bracket..] : "";
            if (head.Length > 0) head = char.ToLowerInvariant(head[0]) + head[1..];
            parts[i] = head + tail;
        }
        return string.Join(".", parts);
    }


    public static IdentityError NotFound(string what)
        => new(IdentityErrorKind.NotFound, "not_found", $"{what} was not found.");

    public static IdentityError Conflict(string message)
        => new(IdentityErrorKind.Conflict, "conflict", message);

    /// <summary>
    /// The caller is signed in but lacks the permission the operation requires. Kept separate from
    /// <see cref="Forbidden"/> so clients can tell "you may not do this at all" from "this specific
    /// change is not allowed" (for example editing the protected Administrator role).
    /// </summary>
    public static IdentityError AccessDenied(string message)
        => new(IdentityErrorKind.Forbidden, "access.denied", message);

    public static IdentityError Forbidden(string message)
        => new(IdentityErrorKind.Forbidden, "forbidden", message);

    /// <summary>One message for every password-reset token failure, so the response never says which part was wrong.</summary>
    public static readonly IdentityError InvalidResetToken = new(
        IdentityErrorKind.Validation, "auth.invalid_reset_token", "The password reset link is invalid or has expired.");

    /// <summary>
    /// No longer returned by login: a distinct "locked" answer would reveal which emails have accounts
    /// (see F-04). Login answers <see cref="InvalidCredentials"/> for a locked account and records the
    /// lockout in the server log. Kept only for callers that build their own account-management flows.
    /// </summary>
    public static readonly IdentityError AccountLocked = new(
        IdentityErrorKind.Forbidden, "auth.account_locked", "The account is temporarily locked due to too many failed attempts. Please try again later.");

    // ---- Google sign-in (owner-approved 2026-12-21) ----

    /// <summary>Google sign-in is disabled/unconfigured or the
    /// born-dark flag is off: the surface answers 404, exactly as
    /// if the routes did not exist (no fake/disabled UI leg).</summary>
    public static readonly IdentityError GoogleNotAvailable = new(
        IdentityErrorKind.NotFound, "auth.google_not_available",
        "Google sign-in is not available.");

    public static readonly IdentityError GoogleAlreadyLinked = new(
        IdentityErrorKind.Conflict, "auth.google_already_linked",
        "Google is already connected to this account.");

    public static readonly IdentityError GoogleNotLinked = new(
        IdentityErrorKind.NotFound, "auth.google_not_linked",
        "Google is not connected to this account.");

    /// <summary>Unlink refused: Google is the account's only
    /// credential. Set a password first, then disconnect.</summary>
    public static readonly IdentityError GoogleLastCredential = new(
        IdentityErrorKind.Conflict, "auth.google_last_credential",
        "Set a password first, then disconnect Google. Otherwise you would be locked out.");

    /// <summary>The account has no password (Google-only). Used
    /// where a password step-up is required (account deletion).</summary>
    public static readonly IdentityError PasswordNotSet = new(
        IdentityErrorKind.Conflict, "auth.password_not_set",
        "This account has no password yet. Set a password first.");

    /// <summary>First-password set refused on the session-only
    /// change-password leg (security review P1-2): a stolen
    /// session must not mint a password and then unlink Google.
    /// The verified-email reset flow is the only first-password
    /// path for a Google-only account.</summary>
    public static readonly IdentityError FirstPasswordViaEmailReset = new(
        IdentityErrorKind.Conflict, "auth.first_password_via_email",
        "This account signs in with Google and has no password yet. "
        + "To set a password, use 'Forgot password' on the sign-in page — "
        + "we will email you a link to your verified email address.");

    /// <summary>Completion refused without saying which fact
    /// collided (email, mobile or subject): the caller proved a
    /// Google identity, not ownership of the colliding account.</summary>
    public static readonly IdentityError GoogleCompletionConflict = new(
        IdentityErrorKind.Conflict, "auth.google_completion_conflict",
        "We could not finish creating your account. Check the mobile number, or sign in if you already have an account.");

    /// <summary>The pending completion record is missing, expired
    /// or already used: start Google sign-in again.</summary>
    public static readonly IdentityError GooglePendingExpired = new(
        IdentityErrorKind.Validation, "auth.google_pending_expired",
        "This Google sign-in has expired. Please start again.");
}
