using System.Security.Cryptography;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Identity.Email;

/// <summary>Writes queued mail to <see cref="IdentityDbContext.EmailOutboxMessages"/>.
/// Shares the caller's scoped context, so an enqueue inside a wider unit of
/// work commits with it; standalone callers get their own SaveChanges here.</summary>
public sealed class IdentityEmailQueue : IIdentityEmailQueue
{
    private readonly IdentityDbContext _db;
    private readonly IdentityEmailPayloadProtector _protector;
    private readonly TimeProvider _time;
    private readonly ILogger<IdentityEmailQueue> _logger;

    public IdentityEmailQueue(
        IdentityDbContext db,
        IdentityEmailPayloadProtector protector,
        TimeProvider time,
        ILogger<IdentityEmailQueue> logger)
    {
        _db = db;
        _protector = protector;
        _time = time;
        _logger = logger;
    }

    public Task EnqueueEmailVerificationAsync(EmailVerificationMessage message, CancellationToken ct = default)
        => EnqueueAsync(
            IdentityEmailKind.EmailVerification, message.UserId,
            new IdentityEmailPayload(message.Email, message.DisplayName, message.Token, null),
            message.ExpiresAt, ct);

    public Task EnqueuePasswordResetAsync(PasswordResetMessage message, CancellationToken ct = default)
        => EnqueueAsync(
            IdentityEmailKind.PasswordReset, message.UserId,
            new IdentityEmailPayload(message.Email, message.DisplayName, message.Token, message.ReturnTo),
            message.ExpiresAt, ct);

    public Task EnqueueRegistrationAttemptNoticeAsync(
        Guid userId, string email, string? displayName, CancellationToken ct = default)
        => EnqueueAsync(
            IdentityEmailKind.RegistrationAttemptNotice, userId,
            new IdentityEmailPayload(email, displayName, null, null),
            tokenExpiresAt: null, ct);

    /// <summary>Must-fix 5 decoy: same work shape as an enqueue (AES-GCM
    /// payload protection, one write-shaped round-trip, one indexed read
    /// against the queue table) with a synthetic id that matches no row,
    /// so nothing is persisted, claimed or sent. Failures are logged by
    /// kind and swallowed — the silent-success answer must stay identical
    /// whether or not mail was really queued.</summary>
    public async Task PerformDecoyWorkAsync(CancellationToken ct = default)
    {
        try
        {
            var decoyId = Guid.NewGuid();
            _ = _protector.Protect(
                decoyId, IdentityEmailKind.PasswordReset,
                new IdentityEmailPayload(
                    "decoy@example.invalid", null,
                    Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), null));

            // Write-shaped: an UPDATE predicate that matches zero rows,
            // mirroring the enqueue insert's round-trip without a row.
            await _db.EmailOutboxMessages
                .Where(m => m.Id == decoyId)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(m => m.LastError, (string?)null), ct);

            _ = await _db.EmailOutboxMessages.AsNoTracking()
                .AnyAsync(m => m.Id == decoyId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                "Enumeration decoy work failed ({ErrorKind}); answer unchanged.",
                ex.GetType().Name);
        }
    }

    private async Task EnqueueAsync(
        IdentityEmailKind kind, Guid userId, IdentityEmailPayload payload,
        DateTime? tokenExpiresAt, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var row = new IdentityEmailOutboxMessage
        {
            Id = Guid.NewGuid(),
            Kind = kind,
            UserId = userId,
            TokenExpiresAt = tokenExpiresAt,
            Status = IdentityEmailStatus.Pending,
            CreatedAt = now,
            NextAttemptAt = now
        };
        row.PayloadCiphertext = _protector.Protect(row.Id, kind, payload);

        _db.EmailOutboxMessages.Add(row);
        await _db.SaveChangesAsync(ct);

        // Kind + ids only: never the recipient, name or token.
        _logger.LogInformation(
            "Queued {Kind} email {MessageId} for user {UserId}.", kind, row.Id, userId);
    }
}
