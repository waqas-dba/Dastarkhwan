using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Identity.Services;

/// <summary>
/// Default <see cref="IIdentityAuditRecorder"/>: appends one row to
/// Identity_AuditLogs and saves it in its own unit of work. Failures are
/// swallowed and logged (see the interface for the discipline).
///
/// IMPORTANT: Each <see cref="RecordAsync"/> call opens its OWN
/// <see cref="IdentityDbContext"/> scope via <see cref="IServiceScopeFactory"/>,
/// so the audit write can NEVER flush unrelated changes staged on a caller's
/// request-scoped context. This removes the N-2 footgun where a service that
/// staged entity changes and then recorded an audit event mid-flight would
/// silently persist half-built changes outside its own transaction.
/// </summary>
public sealed class IdentityAuditRecorder : IIdentityAuditRecorder
{
    private const int MaxIdentifierLength = 320;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<IdentityAuditRecorder> _logger;

    public IdentityAuditRecorder(IServiceScopeFactory scopeFactory, TimeProvider time,
        ILogger<IdentityAuditRecorder> logger)
    {
        _scopeFactory = scopeFactory;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Appends the event and saves it immediately on a dedicated context scope,
    /// isolated from any caller-staged changes. Failures are logged and swallowed
    /// so the authentication outcome is never changed by an audit write failure.
    /// </summary>
    public async Task RecordAsync(string eventType, Guid? userId, string? attemptedIdentifier,
        CancellationToken ct = default)
    {
        var entry = new IdentityAuditLog
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            EventType = eventType,
            AttemptedIdentifier = Clean(attemptedIdentifier),
            CreatedAtUtc = _time.GetUtcNow().UtcDateTime
        };

        // Use a separate context scope so the audit save never flushes the
        // caller's tracked entities (N-2 footgun removed).
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        try
        {
            db.IdentityAuditLogs.Add(entry);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            // Best-effort by design (D-064): the audit trail must never change the
            // authentication outcome, so every failure — including cancellation of
            // the caller's token after the outcome was decided — is logged and
            // swallowed.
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
