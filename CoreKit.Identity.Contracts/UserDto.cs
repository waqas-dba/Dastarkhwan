using System;
using System.Text.Json.Serialization;

namespace CoreKit.Identity.Models;


/// <summary>What the API returns about a user. It has no password hash, by design.</summary>
public sealed class UserDto
{
    public Guid Id { get; set; }

    public string Email { get; set; } = null!;

    public string? Mobile { get; set; }

    public string? DisplayName { get; set; }

    public bool IsActive { get; set; }

    public bool EmailConfirmed { get; set; }

    /// <summary>True when the user has an authenticator (TOTP) enrolled for
    /// platform sign-in (D-146A). The platform Users page previously read a
    /// field the backend never sent and showed every user as MFA "Off".</summary>
    public bool MfaEnrolled { get; set; }

    /// <summary>Audit A-12: administrator-set password must be changed at
    /// next sign-in; the client routes to change-password.</summary>
    public bool MustChangePassword { get; set; }

    /// <summary>True when the account has a password credential.
    /// False for a Google-only account (nullable PasswordHash,
    /// owner-approved 2026-12-21): the client offers "set a
    /// password" instead of "change password", and mobile-number
    /// login does not apply until one is set.</summary>
    public bool HasPassword { get; set; } = true;

    /// <summary>True when the user is an active platform member (D-146A).
    /// Populated on platform user administration reads; false elsewhere
    /// unless the composition supplied the membership check.</summary>
    public bool IsPlatformMember { get; set; }

    /// <summary>Create-response only (final auth review 2026-12-23,
    /// M2): whether the verification email for a just-created
    /// admin-created account was actually accepted by the durable
    /// queue. Queued is not sent and not delivered — it is the
    /// strongest truth available at create time. Null (and omitted
    /// from JSON) on every other read, where the question does not
    /// apply; callers must not read null as either answer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? VerificationEmailQueued { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }
}