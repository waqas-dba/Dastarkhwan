using CoreKit.FeatureFlags.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Subscription.Tests.Support;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// BILL-11 observation O1: the refund-drive marker catches
/// must swallow only on winner-exists proof. A unique
/// violation (SQLite extended 2067) means a concurrent drive
/// staged the marker and the obligation stands; busy/locked
/// (5/6) proves no winner, so Ensure/Touch rethrow for the
/// caller retry/sweep to re-present instead of proceeding
/// marker-less (Ensure: a null version then deleted
/// unconditionally at clear; Touch: the undecided marker
/// silently never landed). The interleavings are simulated
/// deterministically with a SaveChangesInterceptor on the
/// marker insert — busy with no winner row, or a winner row
/// committed through a second context before the unique
/// violation is thrown — the same seam shape as
/// CommissionClaimRaceTests. PostgreSQL takes the same
/// winner-exists branch (23505/40001 re-read); the simulated
/// SQLite error shapes exercise the shared catch logic.
/// </summary>
public sealed class CommissionRefundMarkerRaceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
        { Now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _branchId = Guid.NewGuid();
    private readonly MarkerFault _fault = new();
    private readonly FakeRefundPort _refunds = new();
    private readonly CommissionAccrualProcessor _processor;

    public CommissionRefundMarkerRaceTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection)
                .AddInterceptors(_fault).Options,
            _tenant, _time);
        _db.Database.EnsureCreated();
        // Flag off for every tenant: an accrual-standing refund
        // defers (undecided), so the marker must stand.
        _processor = new CommissionAccrualProcessor(_db, _time,
            new FakeFlags(), facts: null, refundFacts: _refunds);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private DateTime T0 => new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    private SubscriptionDbContext SecondContext() => new(
        _testDb.Builder<SubscriptionDbContext>(_connection).Options,
        _tenant, _time);

    private void SeedAccrual(Guid orderId)
    {
        _db.CommissionAccruals.Add(new CommissionAccrual
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            BranchId = _branchId, OrderId = orderId,
            OrderNumber = "DK-M", Channel = "Storefront",
            OrderType = "Delivery", OrderTotal = 1000m,
            Currency = "PKR", RatePercent = 3m,
            RateSource = "PlanVersion", CommissionAmount = 30m,
            CompletedAtUtc = T0.AddDays(-1),
            AccruedAtUtc = T0.AddDays(-1), IsShadow = false,
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private void SeedOpenException(Guid orderId)
    {
        _db.CommissionExceptions.Add(new CommissionException
        {
            Id = Guid.NewGuid(), TenantId = _tenantId,
            BranchId = _branchId, OrderId = orderId,
            OrderNumber = "DK-M", CompletedAtUtc = T0.AddDays(-1),
            IsShadow = false, Reason = "NoRateConfigured",
            Status = "Open", FirstSeenAtUtc = T0.AddDays(-1),
            LastSeenAtUtc = T0.AddDays(-1), AttemptCount = 1,
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private void SeedRefund(Guid orderId, DateTime? completedAt = null)
        => _refunds.Rows.Add(new CommissionRefundFacts(
            Guid.NewGuid(), orderId, _tenantId, _branchId,
            100m, 100m, T0, 1000m, "PKR",
            completedAt ?? T0.AddDays(-1)));

    private void InsertWinnerMarker(Guid orderId, int attemptCount)
    {
        using var winner = SecondContext();
        winner.CommissionRefundDrives.Add(new CommissionRefundDrive
        {
            OrderId = orderId, TenantId = _tenantId,
            CreatedAtUtc = T0, UpdatedAtUtc = T0,
            AttemptCount = attemptCount,
        });
        winner.SaveChanges();
    }

    private void DeleteMarkerAsConcurrentDrive(Guid orderId)
    {
        using var other = SecondContext();
        var row = other.CommissionRefundDrives
            .IgnoreQueryFilters().Single(x => x.OrderId == orderId);
        other.CommissionRefundDrives.Remove(row);
        other.SaveChanges();
    }

    private static IEnumerable<Exception> Chain(Exception ex)
    {
        for (Exception? current = ex; current is not null;
             current = current.InnerException)
            yield return current;
    }

    private async Task<CommissionRefundDrive?> MarkerAsync(Guid orderId)
        => await _db.CommissionRefundDrives.IgnoreQueryFilters()
            .AsNoTracking().FirstOrDefaultAsync(x => x.OrderId == orderId);

    [Fact]
    public async Task EnsureBusy_NoWinner_Rethrows_RetryLeavesMarkerStanding()
    {
        var orderId = Guid.NewGuid();
        SeedAccrual(orderId);
        SeedRefund(orderId);
        _fault.ArmBusy();

        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => _processor.ProcessRefundsAsync(_tenantId, orderId));

        // Retryable busy reaches the caller (hook/sweep
        // re-presents); no marker was falsely cleared or
        // half-staged, and no reversal was decided.
        Assert.Contains(Chain(ex), x => x is SqliteException { SqliteErrorCode: 5 });
        Assert.Null(await MarkerAsync(orderId));
        Assert.Equal(0, await _db.CommissionAdjustments
            .IgnoreQueryFilters().CountAsync());

        var retry = await _processor.ProcessRefundsAsync(_tenantId, orderId);
        Assert.Equal("FlagOffDeferred", Assert.Single(retry).Outcome);
        var marker = await MarkerAsync(orderId);
        Assert.NotNull(marker);
        Assert.Equal(1, marker!.AttemptCount);
    }

    [Fact]
    public async Task EnsureUniqueWinner_Swallowed_DriveProceedsOnWinnerMarker()
    {
        var orderId = Guid.NewGuid();
        SeedAccrual(orderId);
        SeedRefund(orderId);
        _fault.ArmUniqueWinner(() => InsertWinnerMarker(orderId, 3));

        var result = await _processor.ProcessRefundsAsync(_tenantId, orderId);

        // Winner-exists proof: swallowed, the drive decided
        // against the winner row and Touch bumped its version.
        Assert.Equal("FlagOffDeferred", Assert.Single(result).Outcome);
        var marker = await MarkerAsync(orderId);
        Assert.NotNull(marker);
        Assert.Equal(4, marker!.AttemptCount);
    }

    [Fact]
    public async Task TouchUpsertBusy_NoWinner_Rethrows_RetryRestagesMarker()
    {
        var orderId = Guid.NewGuid();
        SeedOpenException(orderId);
        SeedRefund(orderId);
        // Concurrent decided drive clears the marker after
        // Ensure staged it; this undecided drive's Touch
        // upsert then hits BUSY with no winner row.
        _refunds.OnGetForOrder = () =>
        {
            DeleteMarkerAsConcurrentDrive(orderId);
            _fault.ArmBusy();
        };

        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => _processor.ProcessRefundsAsync(_tenantId, orderId));

        Assert.Contains(Chain(ex), x => x is SqliteException { SqliteErrorCode: 5 });
        Assert.Null(await MarkerAsync(orderId));

        // Caller retry re-presents: waiting outcome, marker
        // standing for the sweep rotation — not dropped.
        var retry = await _processor.ProcessRefundsAsync(_tenantId, orderId);
        Assert.Equal("WaitingOnException", Assert.Single(retry).Outcome);
        Assert.NotNull(await MarkerAsync(orderId));
    }

    [Fact]
    public async Task TouchUpsertUniqueWinner_Swallowed_MarkerStands()
    {
        var orderId = Guid.NewGuid();
        SeedOpenException(orderId);
        SeedRefund(orderId);
        _refunds.OnGetForOrder = () =>
        {
            DeleteMarkerAsConcurrentDrive(orderId);
            _fault.ArmUniqueWinner(() => InsertWinnerMarker(orderId, 7));
        };

        var result = await _processor.ProcessRefundsAsync(_tenantId, orderId);

        Assert.Equal("WaitingOnException", Assert.Single(result).Outcome);
        var marker = await MarkerAsync(orderId);
        Assert.NotNull(marker);
        Assert.Equal(7, marker!.AttemptCount);
    }

    [Fact]
    public async Task ClearWithoutVersion_NeverDeletesMarker()
    {
        // Defensive invariant (O1): a drive that never proved
        // a marker version (unattributable tenant) decides its
        // rows terminally but must not delete a standing
        // marker unconditionally — another drive's obligation
        // is not its to clear.
        var orderId = Guid.NewGuid();
        InsertWinnerMarker(orderId, 2);
        _refunds.Rows.Add(new CommissionRefundFacts(
            Guid.NewGuid(), orderId, _tenantId, _branchId,
            100m, 100m, T0, 1000m, "PKR", CompletedAtUtc: null));

        var result = await _processor.ProcessRefundsAsync(
            Guid.Empty, orderId);

        Assert.Equal("TerminalNoOp", Assert.Single(result).Outcome);
        var marker = await MarkerAsync(orderId);
        Assert.NotNull(marker);
        Assert.Equal(2, marker!.AttemptCount);
    }

    /// <summary>One-shot fault on the marker insert save:
    /// busy with no winner, or the winner committed first
    /// (callback) and then the unique violation a real race
    /// loser would see. Disarms after firing so the retry /
    /// Touch leg runs clean.</summary>
    private sealed class MarkerFault : SaveChangesInterceptor
    {
        private enum Mode { None, Busy, UniqueWinner }
        private Mode _mode;
        private Action? _insertWinner;

        public void ArmBusy() => _mode = Mode.Busy;
        public void ArmUniqueWinner(Action insertWinner)
        {
            _mode = Mode.UniqueWinner;
            _insertWinner = insertWinner;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (_mode != Mode.None
                && eventData.Context!.ChangeTracker
                    .Entries<CommissionRefundDrive>()
                    .Any(x => x.State == EntityState.Added))
            {
                var mode = _mode;
                _mode = Mode.None;
                if (mode == Mode.UniqueWinner)
                {
                    _insertWinner?.Invoke();
                    throw new DbUpdateException(
                        "UNIQUE constraint failed: SUB_CommissionRefundDrives.OrderId",
                        new SqliteException(
                            "UNIQUE constraint failed", 19, 2067));
                }
                throw new DbUpdateException(
                    "database is locked",
                    new SqliteException("database is locked", 5, 5));
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class FakeRefundPort : ICommissionRefundFactsPort
    {
        public List<CommissionRefundFacts> Rows { get; } = new();
        public Action? OnGetForOrder { get; set; }

        public Task<IReadOnlyList<CommissionRefundFacts>> GetForOrderAsync(
            Guid orderId, CancellationToken ct = default)
        {
            var callback = OnGetForOrder;
            OnGetForOrder = null;
            callback?.Invoke();
            return Task.FromResult<IReadOnlyList<CommissionRefundFacts>>(
                Rows.Where(x => x.OrderId == orderId).ToList());
        }

        public Task<CommissionRefundFactsPage> ListRefundsAsync(
            DateTime fromUtc, DateTime? afterRefundedAtUtc,
            Guid? afterOrderPaymentId, int take,
            CancellationToken ct = default)
            => Task.FromResult(new CommissionRefundFactsPage(
                Array.Empty<CommissionRefundFacts>(), null, null, 0));

        public Task<CommissionRefundFactsPage> ListRefundsForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime? afterRefundedAtUtc,
            Guid? afterOrderPaymentId, int take,
            CancellationToken ct = default)
            => Task.FromResult(new CommissionRefundFactsPage(
                Array.Empty<CommissionRefundFacts>(), null, null, 0));
    }

    private sealed class FakeFlags : IFeatureFlagEvaluator
    {
        public Task<bool> IsEnabledAsync(string key, Guid tenantId,
            CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new EvaluatedFeatureFlagsDto(tenantId,
                "Test", 0, new Dictionary<string, bool>()));
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId)
        {
            var previous = Id;
            Id = tenantId;
            return new Restore(this, previous);
        }
        private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable
        { public void Dispose() => tenant.Id = previous; }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
