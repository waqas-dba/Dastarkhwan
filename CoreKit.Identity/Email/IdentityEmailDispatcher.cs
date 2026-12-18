using System.Security.Cryptography;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Email;

/// <summary>
/// Delivers queued identity email through the host's
/// <see cref="IIdentityEmailSender"/> transport. Mirrors the identity outbox
/// dispatcher: claim a batch under one lease (so several host instances can
/// share the queue), send sequentially with a per-send timeout, retry with
/// exponential backoff + jitter, and dead-letter after
/// <see cref="IdentityEmailQueueOptions.MaxAttempts"/>. Terminal rows have
/// their payload ciphertext cleared. Logs carry kind/message/user ids and
/// failure KIND only — never recipient, token or provider error text.
/// </summary>
public sealed class IdentityEmailDispatcher
{
    private readonly IdentityDbContext _db;
    private readonly IIdentityEmailSender _sender;
    private readonly IdentityEmailPayloadProtector _protector;
    private readonly IdentityEmailQueueOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<IdentityEmailDispatcher> _logger;
    private readonly string _leaseOwner =
        $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    public IdentityEmailDispatcher(
        IdentityDbContext db,
        IIdentityEmailSender sender,
        IdentityEmailPayloadProtector protector,
        IOptions<IdentityEmailQueueOptions> options,
        TimeProvider time,
        ILogger<IdentityEmailDispatcher> logger)
    {
        _db = db;
        _sender = sender;
        _protector = protector;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    /// <summary>Claims and attempts one batch. Returns how many were sent.</summary>
    public async Task<int> DispatchPendingAsync(CancellationToken ct = default)
    {
        var now = Now();
        var leaseUntil = now + _options.LeaseDuration;

        var candidateIds = await _db.EmailOutboxMessages.AsNoTracking()
            .Where(m => m.Status == IdentityEmailStatus.Pending
                && m.NextAttemptAt <= now
                && (m.LeaseExpiresAt == null || m.LeaseExpiresAt <= now))
            .OrderBy(m => m.CreatedAt)
            .Select(m => m.Id)
            .Take(_options.BatchSize)
            .ToListAsync(ct);

        if (candidateIds.Count == 0) return 0;

        // Must-fix 5: the claim predicate rechecks EVERY candidate
        // condition, including NextAttemptAt. Between candidate selection
        // and this update another dispatcher may have attempted the row,
        // failed, pushed NextAttemptAt into the future (backoff) and
        // cleared its lease; without the recheck this claim would retry
        // immediately, defeating backoff and double-sending in a storm.
        var claimedRows = await _db.EmailOutboxMessages
            .Where(m => candidateIds.Contains(m.Id)
                && m.Status == IdentityEmailStatus.Pending
                && m.NextAttemptAt <= now
                && (m.LeaseExpiresAt == null || m.LeaseExpiresAt <= now))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.LeaseOwner, _leaseOwner)
                .SetProperty(m => m.LeaseExpiresAt, (DateTime?)leaseUntil)
                .SetProperty(m => m.AttemptCount, m => m.AttemptCount + 1)
                .SetProperty(m => m.LastAttemptAt, (DateTime?)now), ct);

        if (claimedRows == 0) return 0;

        var messages = await _db.EmailOutboxMessages.AsNoTracking()
            .Where(m => candidateIds.Contains(m.Id)
                && m.LeaseOwner == _leaseOwner
                && m.Status == IdentityEmailStatus.Pending)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(ct);

        var sent = 0;
        foreach (var message in messages)
        {
            ct.ThrowIfCancellationRequested();
            if (await DeliverOneAsync(message, ct)) sent++;
        }

        return sent;
    }

    public async Task<IdentityEmailQueueStats> GetStatsAsync(CancellationToken ct = default)
    {
        var pending = await _db.EmailOutboxMessages.AsNoTracking()
            .CountAsync(m => m.Status == IdentityEmailStatus.Pending, ct);
        var deadLettered = await _db.EmailOutboxMessages.AsNoTracking()
            .CountAsync(m => m.Status == IdentityEmailStatus.DeadLettered, ct);
        var oldest = await _db.EmailOutboxMessages.AsNoTracking()
            .Where(m => m.Status == IdentityEmailStatus.Pending)
            .MinAsync(m => (DateTime?)m.CreatedAt, ct);
        return new IdentityEmailQueueStats(
            pending, deadLettered, oldest is null ? null : Now() - oldest.Value);
    }

    /// <summary>Purges terminal rows past retention (payloads already cleared).</summary>
    public async Task<int> PurgeTerminalAsync(CancellationToken ct = default)
    {
        var cutoff = Now().AddDays(-_options.RetentionDays);
        return await _db.EmailOutboxMessages
            .Where(m => (m.Status == IdentityEmailStatus.Sent && m.SentAt < cutoff)
                || (m.Status == IdentityEmailStatus.DeadLettered && m.DeadLetteredAt < cutoff))
            .ExecuteDeleteAsync(ct);
    }

    private async Task<bool> DeliverOneAsync(IdentityEmailOutboxMessage message, CancellationToken ct)
    {
        // A token that already expired must not be mailed: the link is dead
        // on arrival and the holder's remedy is requesting a fresh one.
        if (message.TokenExpiresAt is { } expiresAt && expiresAt <= Now())
        {
            await DeadLetterAsync(message, "token_expired", ct);
            return false;
        }

        // No real transport registered: retry/dead-letter truthfully instead
        // of marking mail "sent" that nobody sent.
        if (_sender is NullIdentityEmailSender)
        {
            await FailAsync(message, "no_sender_configured", ct);
            return false;
        }

        IdentityEmailPayload payload;
        try
        {
            payload = _protector.Unprotect(
                message.Id, message.Kind,
                message.PayloadCiphertext ?? throw new CryptographicException("Payload missing."));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            await FailAsync(message, "payload_unreadable", ct);
            return false;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_options.SendTimeout);
            switch (message.Kind)
            {
                case IdentityEmailKind.EmailVerification:
                    await _sender.SendEmailVerificationAsync(new EmailVerificationMessage(
                        message.UserId, payload.Email, payload.DisplayName,
                        payload.Token!, message.TokenExpiresAt ?? Now()), cts.Token);
                    break;
                case IdentityEmailKind.PasswordReset:
                    await _sender.SendPasswordResetAsync(new PasswordResetMessage(
                        message.UserId, payload.Email, payload.DisplayName,
                        payload.Token!, message.TokenExpiresAt ?? Now(), payload.ReturnTo), cts.Token);
                    break;
                case IdentityEmailKind.RegistrationAttemptNotice:
                    await _sender.SendRegistrationAttemptNoticeAsync(
                        message.UserId, payload.Email, payload.DisplayName, cts.Token);
                    break;
                default:
                    await DeadLetterAsync(message, "unknown_kind", ct);
                    return false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // Failure KIND only: provider messages can embed the recipient.
            await FailAsync(message, ex.GetType().Name, ct);
            return false;
        }

        var now = Now();
        var rows = await _db.EmailOutboxMessages
            .Where(m => m.Id == message.Id
                && m.LeaseOwner == _leaseOwner
                && m.Status == IdentityEmailStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, IdentityEmailStatus.Sent)
                .SetProperty(m => m.SentAt, (DateTime?)now)
                .SetProperty(m => m.PayloadCiphertext, (string?)null)
                .SetProperty(m => m.LeaseOwner, (string?)null)
                .SetProperty(m => m.LeaseExpiresAt, (DateTime?)null)
                .SetProperty(m => m.LastError, (string?)null), ct);

        if (rows == 0)
            _logger.LogWarning(
                "Queued {Kind} email {MessageId} was sent but its lease was lost; it may be sent again.",
                message.Kind, message.Id);
        else
            _logger.LogInformation(
                "Sent {Kind} email {MessageId} for user {UserId} on attempt {Attempts}.",
                message.Kind, message.Id, message.UserId, message.AttemptCount);

        return rows == 1;
    }

    private async Task FailAsync(IdentityEmailOutboxMessage message, string errorKind, CancellationToken ct)
    {
        if (message.AttemptCount >= _options.MaxAttempts)
        {
            await DeadLetterAsync(message, errorKind, ct);
            return;
        }

        var next = Now() + ComputeBackoff(message.AttemptCount);
        await _db.EmailOutboxMessages
            .Where(m => m.Id == message.Id
                && m.LeaseOwner == _leaseOwner
                && m.Status == IdentityEmailStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.NextAttemptAt, next)
                .SetProperty(m => m.LastError, errorKind)
                .SetProperty(m => m.LeaseOwner, (string?)null)
                .SetProperty(m => m.LeaseExpiresAt, (DateTime?)null), ct);

        _logger.LogWarning(
            "Queued {Kind} email {MessageId} for user {UserId} failed ({ErrorKind}); " +
            "retry {Attempts}/{Max} at {NextAttemptAt}.",
            message.Kind, message.Id, message.UserId, errorKind,
            message.AttemptCount, _options.MaxAttempts, next);
    }

    private async Task DeadLetterAsync(IdentityEmailOutboxMessage message, string errorKind, CancellationToken ct)
    {
        var now = Now();
        await _db.EmailOutboxMessages
            .Where(m => m.Id == message.Id
                && m.LeaseOwner == _leaseOwner
                && m.Status == IdentityEmailStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, IdentityEmailStatus.DeadLettered)
                .SetProperty(m => m.DeadLetteredAt, (DateTime?)now)
                .SetProperty(m => m.LastError, errorKind)
                .SetProperty(m => m.PayloadCiphertext, (string?)null)
                .SetProperty(m => m.LeaseOwner, (string?)null)
                .SetProperty(m => m.LeaseExpiresAt, (DateTime?)null), ct);

        // Error level on purpose: this is the failure-alert signal monitoring
        // watches, and the row stays visible in operations health counts.
        _logger.LogError(
            "Queued {Kind} email {MessageId} for user {UserId} dead-lettered after " +
            "{Attempts} attempts ({ErrorKind}); the holder must request a fresh link.",
            message.Kind, message.Id, message.UserId, message.AttemptCount, errorKind);
    }

    private TimeSpan ComputeBackoff(int attempt)
    {
        var seconds = Math.Min(
            _options.MaxBackoff.TotalSeconds,
            _options.BaseBackoff.TotalSeconds * Math.Pow(2, Math.Max(0, attempt - 1)));
        var jitter = 1 + (Random.Shared.NextDouble() * 0.4 - 0.2);
        return TimeSpan.FromSeconds(Math.Min(_options.MaxBackoff.TotalSeconds, seconds * jitter));
    }

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}
