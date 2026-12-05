namespace CoreKit.Identity.Interfaces;

/// <summary>
/// Persists one authentication event to the Identity audit trail (SEC-4).
///
/// Write discipline (D-064): an audit write must NEVER change the authentication
/// outcome. Every event is saved in its own unit of work by the implementation,
/// and a failed save is swallowed and logged — a successful login stays
/// successful and a failed login stays failed even when the audit row cannot be
/// written. Callers therefore never wrap these calls in error handling of their
/// own. The credential-change path offers no SaveChanges to stage into (it is a
/// guarded ExecuteUpdate inside its own transaction), so reset/change events are
/// recorded immediately after that transaction commits, under the same
/// best-effort rule — staging inside it would let an audit failure abort the
/// credential change itself on PostgreSQL, breaking the rule above.
/// </summary>
public interface IIdentityAuditRecorder
{
    /// <summary>
    /// Records one event. Never throws. <paramref name="attemptedIdentifier"/> is
    /// the normalized identifier presented at login; pass null for non-login events.
    /// Passwords, tokens and reset secrets must never be passed here.
    /// </summary>
    Task RecordAsync(string eventType, Guid? userId, string? attemptedIdentifier, CancellationToken ct = default);
}
