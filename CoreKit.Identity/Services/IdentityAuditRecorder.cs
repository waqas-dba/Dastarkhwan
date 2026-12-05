using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Identity.Services;

/// <summary>
/// Default <see cref="IIdentityAuditRecorder"/>: appends one row to
/// Identity_AuditLogs and saves it in its own unit of work. Failures are
/// swallowed and logged (see the interface for the discipline) — and the failed
/// entry is detached, so it cannot poison a later SaveChanges on the shared
/// request-scoped context.
///
/// CALLER WARNING (N-2): the save below runs on the SHARED request-scoped
/// <see cref="IdentityDbContext"/>, so it persists EVERY change currently
/// tracked by that context — not just the audit row. Callers must therefore
/// record only at a moment when no unrelated changes are staged on the scoped
/// context: record after the caller's own unit of work has committed, or
/// before the caller stages anything. Today's call sites are safe on exactly
/// that basis (auth events are recorded post-commit or on a clean context).
/// A future caller that stages changes and then records mid-flight would
/// silently flush its half-built changes early, outside its own transaction
/// discipline. Any new event source must honour this rule — notably
/// PlatformAuthService, the candidate named in D-064 for extending the trail,
/// if it is ever added.
/// </summary>
public sealed class IdentityAuditRecorder : IIdentityAuditRecorder
{
    private const int MaxIdentifierLength = 320;

    private readonly IdentityDbContext _db;
    private readonly TimeProvider _time;
    private readonly ILogger<IdentityAuditRecorder> _logger;

    public IdentityAuditRecorder(IdentityDbContext db, TimeProvider time, ILogger<IdentityAuditRecorder> logger)
    {
        _db = db;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Appends the event and saves it immediately. Because the save runs on the
    /// shared scoped context, it also flushes any other changes the caller has
    /// staged on that context — call ONLY when no unrelated changes are staged
    /// (post-commit, or before staging); see the class remarks (N-2).
    /// </summary>
    public async Task RecordAsync(string eventType, Guid? userId, string? attemptedIdentifier, CancellationToken ct = default)
    {
        var entry = new IdentityAuditLog
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            EventType = eventType,
            AttemptedIdentifier = Clean(attemptedIdentifier),
            CreatedAtUtc = _time.GetUtcNow().UtcDateTime
        };

        try
        {
            _db.IdentityAuditLogs.Add(entry);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            // Best-effort by design (D-064): the audit trail must never change the
            // authentication outcome, so every failure — including cancellation of
            // the caller's token after the outcome was decided — is logged and
            // swallowed. Detach so the unsaved entry is not retried by a later
            // SaveChanges on this context.
            _db.Entry(entry).State = EntityState.Detached;
            _logger.LogWarning(ex,
                "Persisting the {EventType} audit event for user {UserId} failed; the authentication outcome is unchanged.",
                eventType, userId);
        }
    }

    /// <summary>
    /// The identifier is user-typed text. Control characters are replaced, so one
    /// entry can never look like several, and the text is cut to the column length
    /// (the same cleaning Access's audit recorder applies to its details).
    /// </summary>
    private static string? Clean(string? identifier)
    {
        if (identifier is null)
            return null;

        var cleaned = new string(identifier.Select(c => char.IsControl(c) ? ' ' : c).ToArray());

        return cleaned.Length > MaxIdentifierLength ? cleaned[..MaxIdentifierLength] : cleaned;
    }
}

/// <summary>
/// No-op recorder used when a service is constructed without one (direct
/// construction in tools/tests). Production composition always registers the
/// real recorder, so the trail is only absent where a host opted out by
/// constructing services by hand.
/// </summary>
internal sealed class NoOpIdentityAuditRecorder : IIdentityAuditRecorder
{
    public static readonly NoOpIdentityAuditRecorder Instance = new();

    public Task RecordAsync(string eventType, Guid? userId, string? attemptedIdentifier, CancellationToken ct = default)
        => Task.CompletedTask;
}
