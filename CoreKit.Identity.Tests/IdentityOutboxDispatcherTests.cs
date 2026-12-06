using CoreKit.Identity.Outbox;

namespace CoreKit.Identity.Tests;

/// <summary>
/// The Identity outbox dispatcher previously had no tests at all. Each fact pins one
/// dispatch behaviour against persisted state read back through a fresh context:
/// delivery, retry/backoff, dead-lettering, claim exclusivity, foreign leases, and
/// the D-074 sized lease: a batch is claimed under one lease sized so it cannot
/// expire mid-batch (BatchSize × DeliveryTimeout &lt; LeaseDuration, enforced by
/// startup validation), replacing D-073's per-message lease extension.
/// Every dispatcher instance is one actor: its lease owner is generated per
/// instance, and each actor gets its own context, like separate host processes
/// over one database. The clock is the suite's FixedTimeProvider; the fake
/// transport returns promptly in real time (the dispatcher's DeliveryTimeout
/// token uses real time) and moves the fake clock only when a fact says so.
/// </summary>
public sealed class IdentityOutboxDispatcherTests : IDisposable
{
    private readonly TestEnv _env = new();
    private readonly List<IdentityDbContext> _dispatcherContexts = new();

    public void Dispose()
    {
        foreach (var context in _dispatcherContexts) context.Dispose();
        _env.Dispose();
    }

    private DateTime Now => _env.Time.GetUtcNow().UtcDateTime;

    // ---------------- helpers ----------------

    private sealed class ScriptedTransport : IIdentityOutboxTransport
    {
        private readonly Func<IdentityOutboxEnvelope, Task<IdentityOutboxDeliveryResult>> _handler;

        public ScriptedTransport(Func<IdentityOutboxEnvelope, IdentityOutboxDeliveryResult> handler)
            => _handler = envelope => Task.FromResult(handler(envelope));

        public ScriptedTransport(Func<IdentityOutboxEnvelope, Task<IdentityOutboxDeliveryResult>> handler)
            => _handler = handler;

        public List<Guid> DeliveredEventIds { get; } = new();

        public async Task<IdentityOutboxDeliveryResult> DeliverAsync(
            IdentityOutboxEnvelope envelope, CancellationToken ct)
        {
            DeliveredEventIds.Add(envelope.EventId);
            return await _handler(envelope);
        }
    }

    private static ScriptedTransport Accepting()
        => new(_ => IdentityOutboxDeliveryResult.Accepted());

    private IdentityOutboxDispatcher NewDispatcher(
        IIdentityOutboxTransport transport, IdentityOutboxOptions? options = null)
    {
        var context = _env.NewContext();
        _dispatcherContexts.Add(context);
        return new IdentityOutboxDispatcher(
            context,
            transport,
            Options.Create(options ?? new IdentityOutboxOptions()),
            _env.Time,
            NullLogger<IdentityOutboxDispatcher>.Instance);
    }

    private Guid SeedMessage(
        DateTime? createdAt = null,
        DateTime? nextAttemptAt = null,
        int attemptCount = 0,
        string? leaseOwner = null,
        DateTime? leaseExpiresAt = null)
    {
        var eventId = Guid.NewGuid();
        using var db = _env.NewContext();
        db.OutboxMessages.Add(new IdentityOutboxMessage
        {
            EventId = eventId,
            EventType = "Identity.UserDeleted",
            SchemaVersion = 1,
            SubjectUserId = Guid.NewGuid(),
            PayloadJson = "{}",
            OccurredAt = Now,
            CreatedAt = createdAt ?? Now,
            Status = IdentityOutboxStatus.Pending,
            AttemptCount = attemptCount,
            NextAttemptAt = nextAttemptAt ?? Now,
            LeaseOwner = leaseOwner,
            LeaseExpiresAt = leaseExpiresAt
        });
        db.SaveChanges();
        return eventId;
    }

    private async Task<IdentityOutboxMessage> ReadAsync(Guid eventId)
    {
        using var db = _env.NewContext();
        return await db.OutboxMessages.AsNoTracking().SingleAsync(m => m.EventId == eventId);
    }

    // ---------------- delivery outcomes ----------------

    [Fact]
    public async Task SuccessfulDelivery_MarksDelivered_SetsDeliveredAt_AndClearsLease()
    {
        var eventId = SeedMessage();
        var transport = Accepting();
        var dispatcher = NewDispatcher(transport);

        var delivered = await dispatcher.DispatchPendingAsync();

        Assert.Equal(1, delivered);
        Assert.Equal(new[] { eventId }, transport.DeliveredEventIds);
        var row = await ReadAsync(eventId);
        Assert.Equal(IdentityOutboxStatus.Delivered, row.Status);
        Assert.Equal(Now, row.DeliveredAt);
        Assert.Null(row.LeaseOwner);
        Assert.Null(row.LeaseExpiresAt);
        Assert.Equal(1, row.AttemptCount);
    }

    [Fact]
    public async Task RetryLater_StaysPending_ReleasesLease_AndSchedulesBackoffWithError()
    {
        var options = new IdentityOutboxOptions();
        var eventId = SeedMessage();
        var transport = new ScriptedTransport(_ => IdentityOutboxDeliveryResult.RetryLater("broker down"));
        var dispatcher = NewDispatcher(transport, options);

        var delivered = await dispatcher.DispatchPendingAsync();

        Assert.Equal(0, delivered);
        var row = await ReadAsync(eventId);
        Assert.Equal(IdentityOutboxStatus.Pending, row.Status);
        Assert.Null(row.LeaseOwner);
        Assert.Null(row.LeaseExpiresAt);
        Assert.Equal("broker down", row.LastError);
        // Backoff for attempt 1 is BaseBackoff with ±20% jitter, capped at MaxBackoff.
        Assert.True(row.NextAttemptAt >= Now + options.BaseBackoff * 0.8,
            $"NextAttemptAt {row.NextAttemptAt:o} is before the jitter floor {Now + options.BaseBackoff * 0.8:o}");
        Assert.True(row.NextAttemptAt <= Now + options.MaxBackoff,
            $"NextAttemptAt {row.NextAttemptAt:o} exceeds the MaxBackoff cap {Now + options.MaxBackoff:o}");
    }

    [Fact]
    public async Task Rejected_DeadLettersImmediately_AndClearsLease()
    {
        var eventId = SeedMessage();
        var transport = new ScriptedTransport(_ => IdentityOutboxDeliveryResult.Rejected("malformed payload"));
        var dispatcher = NewDispatcher(transport);

        var delivered = await dispatcher.DispatchPendingAsync();

        Assert.Equal(0, delivered);
        var row = await ReadAsync(eventId);
        Assert.Equal(IdentityOutboxStatus.DeadLettered, row.Status);
        Assert.Equal(Now, row.DeadLetteredAt);
        Assert.Equal("malformed payload", row.LastError);
        Assert.Null(row.LeaseOwner);
        Assert.Null(row.LeaseExpiresAt);
    }

    [Fact]
    public async Task RetryLater_WhenAttemptCountReachesMaxAttempts_DeadLetters()
    {
        var options = new IdentityOutboxOptions { MaxAttempts = 2 };
        // Seeded one attempt below the cap: the claim increment takes it to MaxAttempts.
        var eventId = SeedMessage(attemptCount: options.MaxAttempts - 1);
        var transport = new ScriptedTransport(_ => IdentityOutboxDeliveryResult.RetryLater("still down"));
        var dispatcher = NewDispatcher(transport, options);

        var delivered = await dispatcher.DispatchPendingAsync();

        Assert.Equal(0, delivered);
        var row = await ReadAsync(eventId);
        Assert.Equal(options.MaxAttempts, row.AttemptCount);
        Assert.Equal(IdentityOutboxStatus.DeadLettered, row.Status);
        Assert.Equal(Now, row.DeadLetteredAt);
        Assert.Equal("still down", row.LastError);
        Assert.Null(row.LeaseOwner);
        Assert.Null(row.LeaseExpiresAt);
    }

    // ---------------- claiming ----------------

    [Fact]
    public async Task SequentialClaims_TwoDispatchers_TransportInvokedExactlyOnce()
    {
        // Sequential claim exclusivity, not a concurrent race: the two dispatchers run
        // one after another over the same message, and the second finds nothing
        // claimable — the guarded claim update admits exactly one owner.
        var eventId = SeedMessage();
        var transport = Accepting();
        var first = NewDispatcher(transport);
        var second = NewDispatcher(transport);

        var firstDelivered = await first.DispatchPendingAsync();
        var secondDelivered = await second.DispatchPendingAsync();

        Assert.Equal(1, firstDelivered);
        Assert.Equal(0, secondDelivered);
        Assert.Equal(new[] { eventId }, transport.DeliveredEventIds);
        var row = await ReadAsync(eventId);
        Assert.Equal(IdentityOutboxStatus.Delivered, row.Status);
        Assert.Equal(1, row.AttemptCount);
    }

    [Fact]
    public async Task MessageLeasedByAnotherOwner_IsNotClaimedOrDelivered_AndRowUntouched()
    {
        var leaseExpiresAt = Now.AddMinutes(10);
        var eventId = SeedMessage(leaseOwner: "other", leaseExpiresAt: leaseExpiresAt);
        var transport = Accepting();
        var dispatcher = NewDispatcher(transport);

        var delivered = await dispatcher.DispatchPendingAsync();

        Assert.Equal(0, delivered);
        Assert.Empty(transport.DeliveredEventIds);
        var row = await ReadAsync(eventId);
        Assert.Equal(IdentityOutboxStatus.Pending, row.Status);
        Assert.Equal("other", row.LeaseOwner);
        Assert.Equal(leaseExpiresAt, row.LeaseExpiresAt);
        Assert.Equal(0, row.AttemptCount);
    }

    [Fact]
    public async Task MessageWithFutureNextAttemptAt_IsNotClaimed()
    {
        var eventId = SeedMessage(nextAttemptAt: Now.AddMinutes(5));
        var transport = Accepting();
        var dispatcher = NewDispatcher(transport);

        var delivered = await dispatcher.DispatchPendingAsync();

        Assert.Equal(0, delivered);
        Assert.Empty(transport.DeliveredEventIds);
        var row = await ReadAsync(eventId);
        Assert.Equal(IdentityOutboxStatus.Pending, row.Status);
        Assert.Equal(0, row.AttemptCount);
        Assert.Null(row.LeaseOwner);
    }

    // ---------------- D-074: sized lease ----------------

    [Fact]
    public async Task LongBatch_UnderSizedLease_SecondDispatcherClaimsNothing_AndFirstDispatcherCompletes()
    {
        var ids = new[]
        {
            SeedMessage(createdAt: Now),
            SeedMessage(createdAt: Now.AddSeconds(1)),
            SeedMessage(createdAt: Now.AddSeconds(2))
        };

        var secondTransport = Accepting();
        var second = NewDispatcher(secondTransport);
        var secondDelivered = -1;

        // Trace: the first dispatcher claims all 3 messages under one lease expiring
        // at claim time + 5 min (the D-074 default LeaseDuration). During message 1's
        // delivery the clock advances 3 minutes and a second dispatcher runs: its
        // claim query finds nothing, because every row's LeaseExpiresAt (claim + 5 min)
        // is still in the future. The first dispatcher then finishes the batch
        // (~30 s of clock per remaining delivery; total elapsed 3 min + 60 s < 5 min),
        // so no message is ever exposed to reclaim.
        //
        // Under the OLD defaults (BatchSize 20, LeaseDuration 2 min) this is exactly
        // the D-073 bug: the batch lease would have expired at +2 min, so at +3 min
        // the second dispatcher would have claimed the remaining messages and
        // delivered them itself, and the first dispatcher's transport would still
        // have been invoked for them afterwards — a duplicate delivery.
        var firstTransport = new ScriptedTransport(async envelope =>
        {
            if (envelope.EventId == ids[0])
            {
                _env.Time.Advance(TimeSpan.FromMinutes(3));
                secondDelivered = await second.DispatchPendingAsync();
            }
            else
            {
                _env.Time.Advance(TimeSpan.FromSeconds(30));
            }
            return IdentityOutboxDeliveryResult.Accepted();
        });
        var first = NewDispatcher(firstTransport);

        var firstDelivered = await first.DispatchPendingAsync();

        Assert.Equal(3, firstDelivered);
        Assert.Equal(ids, firstTransport.DeliveredEventIds);

        // The second dispatcher claimed and delivered nothing mid-batch.
        Assert.Equal(0, secondDelivered);
        Assert.Empty(secondTransport.DeliveredEventIds);

        foreach (var eventId in ids)
        {
            var row = await ReadAsync(eventId);
            Assert.Equal(IdentityOutboxStatus.Delivered, row.Status);
            // Claimed exactly once — by the first dispatcher only.
            Assert.Equal(1, row.AttemptCount);
            Assert.Null(row.LeaseOwner);
            Assert.Null(row.LeaseExpiresAt);
        }
    }

    [Fact]
    public async Task FullBatch_SlowDeliveriesWithinSizedLease_AllDeliveredBySingleDispatcher()
    {
        // A full batch under the shipped defaults: exactly BatchSize (5) messages.
        var options = new IdentityOutboxOptions();
        var ids = new[]
        {
            SeedMessage(createdAt: Now),
            SeedMessage(createdAt: Now.AddSeconds(1)),
            SeedMessage(createdAt: Now.AddSeconds(2)),
            SeedMessage(createdAt: Now.AddSeconds(3)),
            SeedMessage(createdAt: Now.AddSeconds(4))
        };
        Assert.Equal(options.BatchSize, ids.Length);

        // Trace: each delivery consumes 50 s of clock, so the batch's total delivery
        // time is 5 × 50 s = 250 s — inside the one 300 s claim lease by construction
        // (the startup-validated invariant BatchSize × DeliveryTimeout < LeaseDuration
        // bounds the worst case at 5 × 30 s = 150 s), so no message is ever exposed
        // to reclaim and the single dispatcher delivers the whole batch.
        var transport = new ScriptedTransport(_ =>
        {
            _env.Time.Advance(TimeSpan.FromSeconds(50));
            return IdentityOutboxDeliveryResult.Accepted();
        });
        var dispatcher = NewDispatcher(transport, options);

        var delivered = await dispatcher.DispatchPendingAsync();

        Assert.Equal(ids.Length, delivered);
        Assert.Equal(ids, transport.DeliveredEventIds);
        foreach (var eventId in ids)
        {
            var row = await ReadAsync(eventId);
            Assert.Equal(IdentityOutboxStatus.Delivered, row.Status);
            Assert.Equal(1, row.AttemptCount);
            Assert.Null(row.LeaseOwner);
            Assert.Null(row.LeaseExpiresAt);
        }
    }
}
