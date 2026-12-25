using CoreKit.Tenant.Entities;
using CoreKit.Tenant.Events;
using CoreKit.Tenant.Outbox;
using CoreKit.Tenant.Persistence;
using CoreKit.Tenant.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CoreKit.Tenant.Tests;

public sealed class TenantOutboxDispatcherTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:;Foreign Keys=True");
    private readonly ServiceProvider _provider;
    private readonly FixedTimeProvider _time = new(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly ScriptedTransport _transport = new();
    private readonly TenantOutboxOptions _options = new()
    {
        // Sized to the D-074/D-098 invariant: 5 × 30 s = 2.5 min < 5 min lease.
        BatchSize = 5,
        LeaseDuration = TimeSpan.FromMinutes(5),
        DeliveryTimeout = TimeSpan.FromSeconds(30),
        MaxAttempts = 3,
        BaseBackoff = TimeSpan.FromSeconds(10),
        MaxBackoff = TimeSpan.FromMinutes(5)
    };

    public TenantOutboxDispatcherTests()
    {
        _connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TenantDbContext>(o => o.UseSqlite(_connection));
        services.AddScoped<ITenantOutboxTransport>(_ => _transport);
        _provider = services.BuildServiceProvider();

        using var scope = _provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<TenantDbContext>().Database.EnsureCreated();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    private TenantOutboxDispatcher Dispatcher() => Dispatcher(_options);

    private TenantOutboxDispatcher Dispatcher(TenantOutboxOptions options) => new(
        _provider.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(options),
        _time,
        NullLogger<TenantOutboxDispatcher>.Instance);

    /// <summary>
    /// A second, independent dispatcher actor over the same database (its own
    /// provider and transport, like a separate host process), for the sized-lease
    /// facts. The returned provider owns the actor's services and must be disposed.
    /// </summary>
    private (ServiceProvider Provider, TenantOutboxDispatcher Dispatcher, ScriptedTransport Transport)
        SecondDispatcher(TenantOutboxOptions options)
    {
        var transport = new ScriptedTransport();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<TenantDbContext>(o => o.UseSqlite(_connection));
        services.AddScoped<ITenantOutboxTransport>(_ => transport);
        var provider = services.BuildServiceProvider();
        var dispatcher = new TenantOutboxDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(options),
            _time,
            NullLogger<TenantOutboxDispatcher>.Instance);
        return (provider, dispatcher, transport);
    }

    private void Seed(Guid tenantId, long sequence, Action<TenantOutboxMessage>? tweak = null)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var message = new TenantOutboxMessage
        {
            EventId = Guid.NewGuid(),
            TenantId = tenantId,
            Sequence = sequence,
            EventType = TenantOutboxEventTypes.MemberAdded,
            SchemaVersion = 1,
            PayloadJson = "{}",
            OccurredAt = now,
            CreatedAt = now.AddSeconds(sequence),
            NextAttemptAt = now
        };
        tweak?.Invoke(message);

        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
        db.OutboxMessages.Add(message);
        db.SaveChanges();
    }

    private List<TenantOutboxMessage> Rows()
    {
        using var scope = _provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<TenantDbContext>()
            .OutboxMessages.IgnoreQueryFilters().AsNoTracking().OrderBy(m => m.TenantId).ThenBy(m => m.Sequence).ToList();
    }

    [Fact]
    public async Task DeliversOneTenantStreamInSequenceOrder_OneEventPerRound()
    {
        var tenant = Guid.NewGuid();
        Seed(tenant, 1);
        Seed(tenant, 2);
        Seed(tenant, 3);

        Assert.Equal(1, await Dispatcher().RunOnceAsync(default));
        Assert.Equal(new[] { TenantOutboxStatus.Delivered, TenantOutboxStatus.Pending, TenantOutboxStatus.Pending },
            Rows().Select(r => r.Status).ToArray());

        await Dispatcher().RunOnceAsync(default);
        await Dispatcher().RunOnceAsync(default);

        Assert.Equal(new long[] { 1, 2, 3 }, _transport.Delivered.Select(e => e.Sequence).ToArray());
        Assert.All(Rows(), r => Assert.Equal(TenantOutboxStatus.Delivered, r.Status));
    }

    [Fact]
    public async Task RetryLater_BacksOff_ThenRedeliversAfterTheDelay()
    {
        var tenant = Guid.NewGuid();
        Seed(tenant, 1);
        _transport.Script = _ => TenantOutboxDeliveryResult.RetryLater("downstream down");

        await Dispatcher().RunOnceAsync(default);

        var row = Assert.Single(Rows());
        Assert.Equal(TenantOutboxStatus.Pending, row.Status);
        Assert.Equal(1, row.AttemptCount);
        Assert.Null(row.LeaseOwner);
        Assert.Equal("downstream down", row.LastError);
        Assert.True(row.NextAttemptAt > _time.GetUtcNow().UtcDateTime);

        Assert.Equal(0, await Dispatcher().RunOnceAsync(default));

        _time.Advance(TimeSpan.FromMinutes(1));
        _transport.Script = _ => TenantOutboxDeliveryResult.Accepted();
        Assert.Equal(1, await Dispatcher().RunOnceAsync(default));
        Assert.Equal(TenantOutboxStatus.Delivered, Assert.Single(Rows()).Status);
    }

    [Fact]
    public async Task TransportException_IsRetriedAndRecorded()
    {
        Seed(Guid.NewGuid(), 1);
        _transport.Script = _ => throw new InvalidOperationException("boom");

        await Dispatcher().RunOnceAsync(default);

        var row = Assert.Single(Rows());
        Assert.Equal(TenantOutboxStatus.Pending, row.Status);
        // Sanitized since ce10912: handler/type only, the raw exception message
        // (which can carry secrets/PII) must never reach LastError.
        Assert.Equal("InvalidOperationException: delivery failed", row.LastError);
        Assert.DoesNotContain("boom", row.LastError);
    }

    [Fact]
    public async Task RejectedEvent_IsDeadLettered_AndBlocksOnlyItsOwnTenant()
    {
        var blocked = Guid.NewGuid();
        var other = Guid.NewGuid();
        Seed(blocked, 1);
        Seed(blocked, 2);
        Seed(other, 1);
        _transport.Script = e => e.TenantId == blocked
            ? TenantOutboxDeliveryResult.Rejected("unsupported")
            : TenantOutboxDeliveryResult.Accepted();

        await Dispatcher().RunOnceAsync(default);
        await Dispatcher().RunOnceAsync(default);

        var rows = Rows();
        var blockedRows = rows.Where(r => r.TenantId == blocked).ToList();
        Assert.Equal(TenantOutboxStatus.DeadLettered, blockedRows[0].Status);
        Assert.NotNull(blockedRows[0].DeadLetteredAt);
        Assert.Equal(TenantOutboxStatus.Pending, blockedRows[1].Status);
        Assert.Equal(0, blockedRows[1].AttemptCount);
        Assert.Equal(TenantOutboxStatus.Delivered, rows.Single(r => r.TenantId == other).Status);
    }

    [Fact]
    public async Task ExhaustingMaxAttempts_DeadLetters()
    {
        Seed(Guid.NewGuid(), 1);
        _transport.Script = _ => TenantOutboxDeliveryResult.RetryLater("still down");

        for (var i = 0; i < _options.MaxAttempts; i++)
        {
            await Dispatcher().RunOnceAsync(default);
            _time.Advance(TimeSpan.FromMinutes(10));
        }

        var row = Assert.Single(Rows());
        Assert.Equal(TenantOutboxStatus.DeadLettered, row.Status);
        Assert.Equal(_options.MaxAttempts, row.AttemptCount);
    }

    [Fact]
    public async Task ALiveLease_IsRespected_AndAnExpiredLeaseIsRecovered()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        Seed(Guid.NewGuid(), 1, m =>
        {
            m.LeaseOwner = "crashed-publisher";
            m.LeaseExpiresAt = now.AddMinutes(1);
            m.AttemptCount = 1;
        });

        Assert.Equal(0, await Dispatcher().RunOnceAsync(default));

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await Dispatcher().RunOnceAsync(default));

        var row = Assert.Single(Rows());
        Assert.Equal(TenantOutboxStatus.Delivered, row.Status);
        Assert.Equal(2, row.AttemptCount);
    }

    [Fact]
    public async Task LostLease_CannotAcknowledge_AndTheMessageStaysPending()
    {
        Seed(Guid.NewGuid(), 1);
        _transport.Script = e =>
        {
            // Another publisher takes over the message while this delivery is in flight.
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TenantDbContext>();
            db.OutboxMessages.IgnoreQueryFilters().Where(m => m.EventId == e.EventId)
                .ExecuteUpdate(s => s.SetProperty(m => m.LeaseOwner, "other-publisher"));
            return TenantOutboxDeliveryResult.Accepted();
        };

        await Dispatcher().RunOnceAsync(default);

        var row = Assert.Single(Rows());
        Assert.Equal(TenantOutboxStatus.Pending, row.Status);
        Assert.Equal("other-publisher", row.LeaseOwner);
    }

    [Fact]
    public async Task Stats_ReportBacklogAndDeadLetters()
    {
        Seed(Guid.NewGuid(), 1, m => m.CreatedAt = _time.GetUtcNow().UtcDateTime.AddMinutes(-3));
        Seed(Guid.NewGuid(), 1, m => m.Status = TenantOutboxStatus.DeadLettered);

        var stats = await Dispatcher().GetStatsAsync(default);

        Assert.Equal(1, stats.Pending);
        Assert.Equal(1, stats.DeadLettered);
        Assert.True(stats.OldestPendingAge >= TimeSpan.FromMinutes(3));
    }

    // ---------------- D-098: sized lease (the D-074 standard) ----------------

    [Fact]
    public async Task LongBatch_UnderSizedLease_SecondDispatcherClaimsNothing_AndFirstDispatcherCompletes()
    {
        // One message per tenant: Tenant claims only each tenant's head message,
        // so a multi-message batch spans tenants. CreatedAt staggers the claim
        // order to tenantA, tenantB, tenantC.
        var now = _time.GetUtcNow().UtcDateTime;
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var tenantC = Guid.NewGuid();
        Seed(tenantA, 1, m => m.CreatedAt = now);
        Seed(tenantB, 1, m => m.CreatedAt = now.AddSeconds(1));
        Seed(tenantC, 1, m => m.CreatedAt = now.AddSeconds(2));

        var options = new TenantOutboxOptions();
        var (secondProvider, second, secondTransport) = SecondDispatcher(options);
        using var _ = secondProvider;
        var secondClaimed = -1;

        // Trace: the first dispatcher claims all 3 messages under one lease expiring
        // at claim time + 5 min (the D-098 default LeaseDuration). During tenantA's
        // delivery the clock advances 3 minutes and a second dispatcher runs: its
        // claim query finds nothing, because every row's LeaseExpiresAt (claim + 5 min)
        // is still in the future. The first dispatcher then finishes the batch
        // (~30 s of clock per remaining delivery; total elapsed 3 min + 60 s < 5 min),
        // so no message is ever exposed to reclaim.
        //
        // Under the OLD defaults (BatchSize 20, LeaseDuration 2 min) this is exactly
        // the R-03/DATA-01 bug: the batch lease would have expired at +2 min, so at
        // +3 min the second dispatcher would have claimed the remaining messages and
        // delivered them itself, and the first dispatcher's transport would still
        // have been invoked for them afterwards — a duplicate delivery.
        _transport.AsyncScript = async envelope =>
        {
            if (envelope.TenantId == tenantA)
            {
                _time.Advance(TimeSpan.FromMinutes(3));
                secondClaimed = await second.RunOnceAsync(default);
            }
            else
            {
                _time.Advance(TimeSpan.FromSeconds(30));
            }
            return TenantOutboxDeliveryResult.Accepted();
        };

        var firstClaimed = await Dispatcher(options).RunOnceAsync(default);

        Assert.Equal(3, firstClaimed);
        Assert.Equal(new[] { tenantA, tenantB, tenantC }, _transport.Delivered.Select(e => e.TenantId).ToArray());

        // The second dispatcher claimed and delivered nothing mid-batch.
        Assert.Equal(0, secondClaimed);
        Assert.Empty(secondTransport.Delivered);

        Assert.All(Rows(), r =>
        {
            Assert.Equal(TenantOutboxStatus.Delivered, r.Status);
            // Claimed exactly once — by the first dispatcher only.
            Assert.Equal(1, r.AttemptCount);
            Assert.Null(r.LeaseOwner);
            Assert.Null(r.LeaseExpiresAt);
        });
    }

    [Fact]
    public async Task FullBatch_SlowDeliveriesWithinSizedLease_AllDeliveredBySingleDispatcher()
    {
        // A full batch under the shipped defaults: exactly BatchSize (5) messages,
        // one per tenant (only each tenant's head message is claimable).
        var options = new TenantOutboxOptions();
        var now = _time.GetUtcNow().UtcDateTime;
        var tenants = Enumerable.Range(0, options.BatchSize).Select(_ => Guid.NewGuid()).ToArray();
        for (var i = 0; i < tenants.Length; i++)
        {
            var createdAt = now.AddSeconds(i);
            Seed(tenants[i], 1, m => m.CreatedAt = createdAt);
        }

        // Trace: each delivery consumes 50 s of clock, so the batch's total delivery
        // time is 5 × 50 s = 250 s — inside the one 300 s claim lease by construction
        // (the startup-validated invariant BatchSize × DeliveryTimeout < LeaseDuration
        // bounds the worst case at 5 × 30 s = 150 s), so no message is ever exposed
        // to reclaim and the single dispatcher delivers the whole batch.
        _transport.Script = _ =>
        {
            _time.Advance(TimeSpan.FromSeconds(50));
            return TenantOutboxDeliveryResult.Accepted();
        };

        var claimed = await Dispatcher(options).RunOnceAsync(default);

        Assert.Equal(tenants.Length, claimed);
        Assert.Equal(tenants.Length, _transport.Delivered.Count);
        Assert.All(Rows(), r =>
        {
            Assert.Equal(TenantOutboxStatus.Delivered, r.Status);
            Assert.Equal(1, r.AttemptCount);
            Assert.Null(r.LeaseOwner);
            Assert.Null(r.LeaseExpiresAt);
        });
    }

    private sealed class ScriptedTransport : ITenantOutboxTransport
    {
        public List<TenantOutboxEnvelope> Delivered { get; } = new();

        public Func<TenantOutboxEnvelope, TenantOutboxDeliveryResult> Script { get; set; }
            = _ => TenantOutboxDeliveryResult.Accepted();

        /// <summary>When set, takes precedence over <see cref="Script"/> (for facts that must act mid-delivery).</summary>
        public Func<TenantOutboxEnvelope, Task<TenantOutboxDeliveryResult>>? AsyncScript { get; set; }

        public async Task<TenantOutboxDeliveryResult> DeliverAsync(TenantOutboxEnvelope envelope, CancellationToken ct)
        {
            var result = AsyncScript is not null ? await AsyncScript(envelope) : Script(envelope);
            if (result.Outcome == TenantOutboxDeliveryOutcome.Accepted)
                Delivered.Add(envelope);
            return result;
        }
    }
}