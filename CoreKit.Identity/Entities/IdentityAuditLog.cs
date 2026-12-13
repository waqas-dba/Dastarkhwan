namespace CoreKit.Identity.Entities;

/// <summary>
/// One persisted authentication event (SEC-4): login success/failure, lockout,
/// credential-change rejection, password-reset completion, refresh-token reuse.
/// Append-only forensic record — nothing updates or deletes these rows in code.
/// Read back through IIdentityAuditLog (T4-05, GET /platform/users/audit,
/// identity.users.read).
///
/// UserId is a plain nullable column with NO foreign key: a failed login for an
/// unknown identifier has no user, and the row must survive deletion of the user
/// it describes (the same no-FK posture Tenant takes for its audit/outbox rows).
/// Passwords, tokens and reset secrets are never stored here — only the event
/// type, the user link, and the identifier as presented at login.
/// </summary>
public sealed class IdentityAuditLog
{
    public Guid Id { get; set; }

    /// <summary>The account the event concerns. Null when the attempted identifier resolved to no account.</summary>
    public Guid? UserId { get; set; }

    /// <summary>One of <see cref="Constants.IdentityAuditEventTypes"/> — a closed vocabulary, never free text.</summary>
    public string EventType { get; set; } = null!;

    /// <summary>
    /// For login events: the identifier as presented, in its normalized form (normalized email,
    /// E.164 mobile, or the trimmed raw text when it is neither). Null for non-login events.
    /// </summary>
    public string? AttemptedIdentifier { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}
