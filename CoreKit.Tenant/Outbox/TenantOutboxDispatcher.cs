using System.Diagnostics;
using System.Diagnostics.Metrics;
using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Tenant.Outbox;

/// <summary>
/// At-least-once outbox publisher. Each database step is its own short statement in its own scope, and the
/// delivery to the consumer runs with NO DbContext or transaction open.
///
/// Ordering: only the lowest not-yet-delivered message of a tenant is eligible, so a tenant's events are
/// delivered one at a time in sequence order. A dead-lettered message blocks later events of that tenant.
/// Multiple instances: a claim is a conditional UPDATE, so only one instance wins a message.
/// Crashes: a crashed claim expires after the lease and is claimed again; the consumer deduplicates.
///
/// The dispatcher is a system-scope primitive (RLS plan §5): it works across all tenants with no
/// tenant resolved, so every query bypasses the context's fail-closed tenant filter explicitly
/// (D-081) and carries its own status/lease predicates.
/// </summary>
public sealed class TenantOutboxDispatcher
{
    private static readonly Meter Meter = new("CoreKit.Tenant.Outbox");
    private static readonly Counter<long> DeliveredCounter = Meter.CreateCounter<long>("outbox.delivered");
    private static readonly Counter<long> RetriedCounter = Meter.CreateCounter<long>("outbox.retried");
    private static readonly Counter<long> DeadLetteredCounter = Meter.CreateCounter<long>("outbox.dead_lettered");
    private static readonly Counter<long> LeaseLostCounter = Meter.CreateCounter<long>("outbox.lease_lost");

    private const int MaxErrorLength = 2000;

    private readonly IServiceScopeFactory _scopes;
    private readonly TenantOutboxOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<TenantOutboxDispatcher> _logger;
    private readonly string _owner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    public TenantOutboxDispatcher(
        IServiceScopeFactory scopes,
        IOptions<TenantOutboxOptions> options,
        TimeProvider time,
        ILogger<TenantOutboxDispatcher> logger)
    {
        _scopes = scopes;
        _options = options.Value;
        _time = time;
        _logger = logger;
    }

    /// <summary>Claims one batch, delivers it, and returns how many messages were claimed.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var batch = await ClaimBatchAsync(ct);

        if (batch.Count == 0)
        {
            stopwatch.Stop();
            _logger.LogDebug("[OUTBOX] No due pending messages.");
            return 0;
        }

        _logger.LogInformation(
            "[DISPATCHER] Batch claimed | Count={Count} | MaxAttempts={MaxAttempts}",
            batch.Count, _options.MaxAttempts);

        foreach (var envelope in batch)
        {
            ct.ThrowIfCancellationRequested();

            await DeliverOneAsync(envelope, ct);
        }

        stopwatch.Stop();
        _logger.LogInformation(
            "[DISPATCHER] Batch completed | Claimed={Claimed} | DurationMs={DurationMs}",
            batch.Count, stopwatch.ElapsedMilliseconds);
        return batch.Count;
    }

    public async Task<TenantOutboxStats> GetStatsAsync(CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();

        var pending = await db.OutboxMessages.IgnoreQueryFilters().CountAsync(m => m.Status == TenantOutboxStatus.Pending, ct);
        var dead = await db.OutboxMessages.IgnoreQueryFilters().CountAsync(m => m.Status == TenantOutboxStatus.DeadLettered, ct);
        var oldest = await db.OutboxMessages.IgnoreQueryFilters()
            .Where(m => m.Status == TenantOutboxStatus.Pending)
            .OrderBy(m => m.CreatedAt)
            .Select(m => (DateTime?)m.CreatedAt)
            .FirstOrDefaultAsync(ct);

        return new TenantOutboxStats(pending, dead, oldest is null ? null : Now() - oldest.Value);
    }

    /// <summary>
    /// Marks a dead-lettered message as skipped (Delivered) so subsequent sequenced events for
    /// the same tenant are unblocked after operator review.
    /// </summary>
    public async Task<bool> SkipDeadLetterAsync(Guid eventId, string? reason = null, CancellationToken ct = default)
    {
        if (eventId == Guid.Empty)
            return false;

        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
        var now = Now();
        var note = Truncate(string.IsNullOrWhiteSpace(reason) ? "Skipped by operator." : $"Skipped by operator: {reason.Trim()}");

        var rows = await db.OutboxMessages.IgnoreQueryFilters()
            .Where(m => m.EventId == eventId && m.Status == TenantOutboxStatus.DeadLettered)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, TenantOutboxStatus.Delivered)
                .SetProperty(m => m.DeliveredAt, (DateTime?)now)
                .SetProperty(m => m.LastError, note), ct);

        return rows == 1;
    }

    /// <summary>
    /// Returns a dead-lettered message to Pending with AttemptCount reset so it can be retried
    /// after the underlying handler or configuration fault is fixed.
    /// </summary>
    public async Task<bool> RequeueDeadLetterAsync(Guid eventId, CancellationToken ct = default)
    {
        if (eventId == Guid.Empty)
            return false;

        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
        var now = Now();

        var rows = await db.OutboxMessages.IgnoreQueryFilters()
            .Where(m => m.EventId == eventId && m.Status == TenantOutboxStatus.DeadLettered)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, TenantOutboxStatus.Pending)
                .SetProperty(m => m.AttemptCount, 0)
                .SetProperty(m => m.NextAttemptAt, now)
                .SetProperty(m => m.DeadLetteredAt, (DateTime?)null)
                .SetProperty(m => m.LeaseOwner, (string?)null)
                .SetProperty(m => m.LeaseExpiresAt, (DateTime?)null), ct);

        return rows == 1;
    }

    private async Task<IReadOnlyList<TenantOutboxEnvelope>> ClaimBatchAsync(CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();

        var now = Now();
        var leaseUntil = now + _options.LeaseDuration;

        var candidateIds = await db.OutboxMessages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.Status == TenantOutboxStatus.Pending
                && m.NextAttemptAt <= now
                && (m.LeaseExpiresAt == null || m.LeaseExpiresAt <= now)
                && !db.OutboxMessages.IgnoreQueryFilters().Any(p => p.TenantId == m.TenantId
                    && p.Sequence < m.Sequence
                    && p.Status != TenantOutboxStatus.Delivered))
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Sequence)
            .Select(m => m.EventId)
            .Take(_options.BatchSize)
            .ToListAsync(ct);

        if (candidateIds.Count == 0)
            return Array.Empty<TenantOutboxEnvelope>();

        // One conditional bulk UPDATE claims all unleased candidates atomically.
        var claimedRows = await db.OutboxMessages.IgnoreQueryFilters()
            .Where(m => candidateIds.Contains(m.EventId)
                        && m.Status == TenantOutboxStatus.Pending
                        && (m.LeaseExpiresAt == null || m.LeaseExpiresAt <= now))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.LeaseOwner, _owner)
                .SetProperty(m => m.LeaseExpiresAt, (DateTime?)leaseUntil)
                .SetProperty(m => m.AttemptCount, m => m.AttemptCount + 1)
                .SetProperty(m => m.LastAttemptAt, (DateTime?)now), ct);

        if (claimedRows == 0)
            return Array.Empty<TenantOutboxEnvelope>();

        var messages = await db.OutboxMessages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => candidateIds.Contains(m.EventId)
                        && m.LeaseOwner == _owner
                        && m.Status == TenantOutboxStatus.Pending)
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Sequence)
            .ToListAsync(ct);

        return messages.Select(m => new TenantOutboxEnvelope(
            m.EventId, m.TenantId, m.Sequence, m.EventType, m.SchemaVersion, m.SubjectUserId,
            m.MembershipGeneration, m.PayloadJson, m.OccurredAt, m.AttemptCount)).ToList();
    }

    private async Task DeliverOneAsync(TenantOutboxEnvelope envelope, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation(
            "[OUTBOX] Processing message | MessageId={MessageId} | Type={Type} | TenantId={TenantId} | Sequence={Sequence} | Attempt={Attempt}",
            envelope.EventId, envelope.EventType, envelope.TenantId, envelope.Sequence, envelope.AttemptCount);

        TenantOutboxDeliveryResult result;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.DeliveryTimeout);

            // No DbContext is open here. The transport gets its own scope and its own connections.
            await using var scope = _scopes.CreateAsyncScope();
            var transport = scope.ServiceProvider.GetRequiredService<ITenantOutboxTransport>();
            result = await transport.DeliverAsync(envelope, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down. Leave the lease alone: it expires and the message is claimed again.
            throw;
        }
        catch (Exception ex)
        {
            result = TenantOutboxDeliveryResult.RetryLater($"{ex.GetType().Name}: delivery failed");
        }

        stopwatch.Stop();

        switch (result.Outcome)
        {
            case TenantOutboxDeliveryOutcome.Accepted:
                await AcknowledgeAsync(envelope, ct, stopwatch.Elapsed);
                break;

            case TenantOutboxDeliveryOutcome.Rejected:
                await FailAsync(envelope, result.Error, deadLetter: true, ct, stopwatch.Elapsed);
                break;

            default:
                await FailAsync(envelope, result.Error, deadLetter: envelope.AttemptCount >= _options.MaxAttempts, ct, stopwatch.Elapsed);
                break;
        }
    }

    private async Task AcknowledgeAsync(TenantOutboxEnvelope envelope, CancellationToken ct, TimeSpan duration)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
        var now = Now();

        // Only the current lease holder may acknowledge. If the lease was lost, the message is simply
        // delivered again later; that is safe because the consumer deduplicates on EventId.
        var rows = await db.OutboxMessages.IgnoreQueryFilters()
            .Where(m => m.EventId == envelope.EventId
                        && m.LeaseOwner == _owner
                        && m.Status == TenantOutboxStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, TenantOutboxStatus.Delivered)
                .SetProperty(m => m.DeliveredAt, (DateTime?)now)
                .SetProperty(m => m.LeaseOwner, (string?)null)
                .SetProperty(m => m.LeaseExpiresAt, (DateTime?)null)
                .SetProperty(m => m.LastError, (string?)null), ct);

        if (rows == 1)
        {
            DeliveredCounter.Add(1);
            _logger.LogInformation(
                "[OUTBOX] Message completed | MessageId={MessageId} | Type={Type} | TenantId={TenantId} | Sequence={Sequence} | Attempt={Attempt} | DurationMs={DurationMs}",
                envelope.EventId, envelope.EventType, envelope.TenantId, envelope.Sequence, envelope.AttemptCount, duration.TotalMilliseconds);
        }
        else
        {
            LeaseLostCounter.Add(1);
            _logger.LogWarning(
                "[DISPATCHER] Lease lost | MessageId={MessageId} | Type={Type} | Attempt={Attempt}; redelivery expected.",
                envelope.EventId, envelope.EventType, envelope.AttemptCount);
        }
    }

    private async Task FailAsync(TenantOutboxEnvelope envelope, string? error, bool deadLetter, CancellationToken ct, TimeSpan duration)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
        var now = Now();
        var text = Truncate(error);

        var query = db.OutboxMessages.IgnoreQueryFilters().Where(m => m.EventId == envelope.EventId
                                                  && m.LeaseOwner == _owner
                                                  && m.Status == TenantOutboxStatus.Pending);

        int rows;
        if (deadLetter)
        {
            rows = await query.ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, TenantOutboxStatus.DeadLettered)
                .SetProperty(m => m.DeadLetteredAt, (DateTime?)now)
                .SetProperty(m => m.LeaseOwner, (string?)null)
                .SetProperty(m => m.LeaseExpiresAt, (DateTime?)null)
                .SetProperty(m => m.LastError, text), ct);

            if (rows == 1)
            {
                DeadLetteredCounter.Add(1);
                _logger.LogError(
                    "[OUTBOX] Message dead-lettered | MessageId={MessageId} | Type={Type} | TenantId={TenantId} | Sequence={Sequence} | Attempt={Attempt}/{Max} | DurationMs={DurationMs} | ErrorType={ErrorType}",
                    envelope.EventId, envelope.EventType, envelope.TenantId, envelope.Sequence, envelope.AttemptCount, _options.MaxAttempts, duration.TotalMilliseconds, text);
            }
        }
        else
        {
            var next = now + Backoff(envelope.AttemptCount);
            rows = await query.ExecuteUpdateAsync(s => s
                .SetProperty(m => m.NextAttemptAt, next)
                .SetProperty(m => m.LeaseOwner, (string?)null)
                .SetProperty(m => m.LeaseExpiresAt, (DateTime?)null)
                .SetProperty(m => m.LastError, text), ct);

            if (rows == 1)
            {
                RetriedCounter.Add(1);
                _logger.LogWarning(
                    "[OUTBOX] Retry scheduled | MessageId={MessageId} | Type={Type} | TenantId={TenantId} | Sequence={Sequence} | Attempt={Attempt}/{Max} | NextAttempt={NextAttempt} | DurationMs={DurationMs} | ErrorType={ErrorType}",
                    envelope.EventId, envelope.EventType, envelope.TenantId, envelope.Sequence, envelope.AttemptCount, _options.MaxAttempts, next, duration.TotalMilliseconds, text);
            }
        }

        if (rows != 1)
            LeaseLostCounter.Add(1);
    }

    private TimeSpan Backoff(int attempt)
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