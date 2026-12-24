using System.Diagnostics;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Outbox;
using CoreKit.Identity.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Identity.Outbox;

public sealed class IdentityOutboxDispatcher
{
    private const int MaxErrorLength = 512;

    private readonly IdentityDbContext _db;
    private readonly IIdentityOutboxTransport _transport;
    private readonly IdentityOutboxOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<IdentityOutboxDispatcher> _logger;
    private readonly string _leaseOwner =
        $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    public IdentityOutboxDispatcher(
        IdentityDbContext db,
        IIdentityOutboxTransport transport,
        IOptions<IdentityOutboxOptions> options,
        TimeProvider time,
        ILogger<IdentityOutboxDispatcher> logger)
    {
        _db = db;
        _transport = transport;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    public async Task<int> DispatchPendingAsync(CancellationToken ct = default)
    {
        var now = Now();
        var leaseUntil = now + _options.LeaseDuration;

        var candidateIds = await _db.OutboxMessages.AsNoTracking()
            .Where(m => m.Status == IdentityOutboxStatus.Pending
                && m.NextAttemptAt <= now
                && (m.LeaseExpiresAt == null || m.LeaseExpiresAt <= now))
            .OrderBy(m => m.CreatedAt)
            .Select(m => m.EventId)
            .Take(_options.BatchSize)
            .ToListAsync(ct);

        if (candidateIds.Count == 0)
        {
            _logger.LogDebug("[OUTBOX] No due pending messages.");
            return 0;
        }

        var claimedRows = await _db.OutboxMessages
            .Where(m => candidateIds.Contains(m.EventId)
                && m.Status == IdentityOutboxStatus.Pending
                && (m.LeaseExpiresAt == null || m.LeaseExpiresAt <= now))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.LeaseOwner, _leaseOwner)
                .SetProperty(m => m.LeaseExpiresAt, (DateTime?)leaseUntil)
                .SetProperty(m => m.AttemptCount, m => m.AttemptCount + 1)
                .SetProperty(m => m.LastAttemptAt, (DateTime?)now), ct);

        if (claimedRows == 0)
        {
            _logger.LogDebug("[OUTBOX] Batch was claimed by another dispatcher; nothing processed.");
            return 0;
        }

        var messages = await _db.OutboxMessages.AsNoTracking()
            .Where(m => candidateIds.Contains(m.EventId)
                && m.LeaseOwner == _leaseOwner
                && m.Status == IdentityOutboxStatus.Pending)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(ct);

        _logger.LogInformation(
            "[DISPATCHER] Batch claimed | Count={Count} | Attempt={Attempt}",
            messages.Count, _options.MaxAttempts);

        var delivered = 0;
        foreach (var message in messages)
        {
            ct.ThrowIfCancellationRequested();

            if (await DeliverOneAsync(message, ct)) delivered++;
        }

        if (delivered > 0)
            _logger.LogInformation("[DISPATCHER] Batch completed | Delivered={Delivered} | Claimed={Claimed}", delivered, messages.Count);

        return delivered;
    }

    private async Task<bool> DeliverOneAsync(IdentityOutboxMessage message, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "[OUTBOX] Processing message | MessageId={MessageId} | Type={Type} | Attempt={Attempt}",
            message.EventId, message.EventType, message.AttemptCount);

        var envelope = new IdentityOutboxEnvelope(
            message.EventId, message.EventType, message.SchemaVersion, message.SubjectUserId,
            message.PayloadJson, message.OccurredAt, message.AttemptCount);

        IdentityOutboxDeliveryResult result;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_options.DeliveryTimeout);
            result = await _transport.DeliverAsync(envelope, cts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            result = IdentityOutboxDeliveryResult.RetryLater($"{ex.GetType().Name}: delivery failed");
        }

        var now = Now();
        var error = Truncate(result.Error);
        stopwatch.Stop();

        if (result.Outcome == IdentityOutboxDeliveryOutcome.Accepted)
        {
            var rows = await _db.OutboxMessages
                .Where(m => m.EventId == message.EventId
                    && m.LeaseOwner == _leaseOwner
                    && m.Status == IdentityOutboxStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Status, IdentityOutboxStatus.Delivered)
                    .SetProperty(m => m.DeliveredAt, (DateTime?)now)
                    .SetProperty(m => m.LeaseOwner, (string?)null)
                    .SetProperty(m => m.LeaseExpiresAt, (DateTime?)null)
                    .SetProperty(m => m.LastError, (string?)null), ct);

            if (rows == 0)
                _logger.LogWarning(
                    "[DISPATCHER] Lease lost | MessageId={MessageId} | Type={Type} | Attempt={Attempt}; redelivery expected.",
                    message.EventId, message.EventType, message.AttemptCount);
            else
            {
                _logger.LogInformation(
                    "[OUTBOX] Message completed | MessageId={MessageId} | Type={Type} | Attempt={Attempt} | DurationMs={DurationMs}",
                    message.EventId, message.EventType, message.AttemptCount, stopwatch.ElapsedMilliseconds);
            }

            return rows == 1;
        }

        var deadLetter = result.Outcome == IdentityOutboxDeliveryOutcome.Rejected
            || message.AttemptCount >= _options.MaxAttempts;

        if (deadLetter)
        {
            await _db.OutboxMessages
                .Where(m => m.EventId == message.EventId
                    && m.LeaseOwner == _leaseOwner
                    && m.Status == IdentityOutboxStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Status, IdentityOutboxStatus.DeadLettered)
                    .SetProperty(m => m.DeadLetteredAt, (DateTime?)now)
                    .SetProperty(m => m.LastError, error)
                    .SetProperty(m => m.LeaseOwner, (string?)null)
                    .SetProperty(m => m.LeaseExpiresAt, (DateTime?)null), ct);

            _logger.LogError(
                "[OUTBOX] Message dead-lettered | MessageId={MessageId} | Type={Type} | Attempt={Attempt} | ErrorType={ErrorType}",
                message.EventId, message.EventType, message.AttemptCount, error);
        }
        else
        {
            var next = now + ComputeBackoff(message.AttemptCount);
            await _db.OutboxMessages
                .Where(m => m.EventId == message.EventId
                    && m.LeaseOwner == _leaseOwner
                    && m.Status == IdentityOutboxStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.NextAttemptAt, next)
                    .SetProperty(m => m.LastError, error)
                    .SetProperty(m => m.LeaseOwner, (string?)null)
                    .SetProperty(m => m.LeaseExpiresAt, (DateTime?)null), ct);

            _logger.LogWarning(
                "[OUTBOX] Retry scheduled | MessageId={MessageId} | Type={Type} | Attempt={Attempt}/{Max} | NextAttempt={NextAttempt} | ErrorType={ErrorType}",
                message.EventId, message.EventType, message.AttemptCount, _options.MaxAttempts, next, error);
        }

        return false;
    }

    private TimeSpan ComputeBackoff(int attempt)
    {
        var seconds = Math.Min(
            _options.MaxBackoff.TotalSeconds,
            _options.BaseBackoff.TotalSeconds * Math.Pow(2, Math.Max(0, attempt - 1)));
        var jitter = 1 + (Random.Shared.NextDouble() * 0.4 - 0.2);
        return TimeSpan.FromSeconds(Math.Min(_options.MaxBackoff.TotalSeconds, seconds * jitter));
    }

    private static string? Truncate(string? text)
        => text is { Length: > MaxErrorLength } ? text[..MaxErrorLength] : text;

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;
}