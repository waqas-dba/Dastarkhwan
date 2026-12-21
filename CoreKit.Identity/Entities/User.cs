using System;
using System.Collections.Generic;
using System.Text;

namespace CoreKit.Identity.Entities;

public sealed class User
{
    public Guid Id { get; set; }

    public string Email { get; set; } = null!;

    /// <summary>Upper-case, trimmed copy of Email. The database enforces that it is unique.</summary>
    public string NormalizedEmail { get; set; } = null!;

    /// <summary>
    /// Null for a Google-only account (owner-approved 2026-12-21):
    /// no password is forced at Google signup; one can be set later
    /// in account settings (min 10, existing hasher) or through the
    /// verified-email reset flow. Until then password login —
    /// including mobile-number login — refuses cleanly, and Google
    /// cannot be unlinked (it is the only credential).
    /// </summary>
    public string? PasswordHash { get; set; }

    public string? DisplayName { get; set; }

    public bool IsActive { get; set; }

    public bool EmailConfirmed { get; set; }

    /// <summary>
    /// The account's mobile number, stored normalized to E.164 (+92…) by
    /// MobileValidator at every write path (D-044). Collected mandatorily at
    /// signup but never verified — verification is by email only. Since D-044
    /// the mobile is also a login identifier alongside the email.
    /// </summary>
    public string? Mobile { get; set; }

    /// <summary>
    /// Canonical E.164 copy of Mobile; carries the unique filtered index and is
    /// the lookup key for phone login and contact reads. Null for legacy rows
    /// created before a phone was collected.
    /// </summary>
    public string? NormalizedMobile { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    /// <summary>Number of consecutive failed login attempts. Resets to 0 on successful login.</summary>
    public int AccessFailedCount { get; set; }

    /// <summary>Lockout end time. When set and in the future, login is refused.</summary>
    public DateTime? LockoutEnd { get; set; }

    /// <summary>
    /// Concurrency guard for credential state. Incremented atomically on a successful password
    /// change, an administrator password reset and an account deactivation; read together with
    /// the password hash at login and with the user row at refresh and session issuance, so a
    /// stale credential cannot create a session. Not incremented for password rehashing or email
    /// confirmation. Access tokens carry this version as the `secver` claim, and it is
    /// validated on every request (D-03): a token whose `secver` no longer matches the
    /// current version, or whose user is inactive, is rejected. The current
    /// (SecurityVersion, IsActive) pair is cached for SecurityVersionCacheSeconds
    /// (30 seconds by default), so a bump invalidates outstanding access tokens within
    /// that TTL rather than at expiry.
    /// </summary>
    public int SecurityVersion { get; set; }
    /// <summary>AES-GCM encrypted TOTP seed for platform-only login; the plaintext seed is never persisted.</summary>
    public string? PlatformTotpSecret { get; set; }
    public bool PlatformTotpEnabled { get; set; }
    /// <summary>The last TOTP time step consumed by platform MFA. Prevents replay, including concurrent requests.</summary>
    public long? PlatformTotpLastUsedStep { get; set; }

    /// <summary>
    /// Consecutive failed platform TOTP codes. Deliberately separate from
    /// <see cref="AccessFailedCount"/>: a successful password login (which resets the password
    /// counter) must not launder TOTP guesses, so this counter is only reset by a successful
    /// TOTP verification or by lockout expiry handling in the platform auth service.
    /// </summary>
    public int PlatformTotpFailedCount { get; set; }

    /// <summary>
    /// Single-use enrollment token for MFA enrollment (admin-issued). Only the
    /// token's SHA-256 hash is stored (the house stored-token standard, D-102):
    /// the raw token is shown once at issuance and never persisted. Null when
    /// not actively enrolling. One-time use only: consumed atomically when
    /// enrollment begins, or cleared on revocation or expiry.
    /// </summary>
    public string? EnrollmentToken { get; set; }

    /// <summary>
    /// When the stored enrollment-token hash stops being accepted. Set at
    /// issuance (now + PlatformTotpOptions.EnrollmentTokenHours) and cleared
    /// together with <see cref="EnrollmentToken"/> in every path. Null whenever
    /// no token is outstanding; a stored token with no expiry is never accepted.
    /// </summary>
    public DateTime? EnrollmentTokenExpiresAt { get; set; }

    /// <summary>Platform TOTP lockout end time. When set and in the future, platform MFA verification is refused.</summary>
    public DateTime? PlatformTotpLockoutEnd { get; set; }

    /// <summary>Audit A-12: true when an administrator set/reset this
    /// password; the holder must change it at next sign-in (token
    /// validation admits only the change-password/me paths until then).</summary>
    public bool MustChangePassword { get; set; }

    /// <summary>Audit A-15: bumped on every password-reset request; the
    /// reset token MAC covers it, so only the newest link works.</summary>
    public int PasswordResetGeneration { get; set; }

    /// <summary>Audit A-15: last reset request time, for the DB-backed
    /// (restart/multi-instance safe) resend cooldown.</summary>
    public DateTime? LastPasswordResetRequestedAtUtc { get; set; }

    public ICollection<RefreshToken> RefreshTokens { get; set; } = new List<RefreshToken>();
}
