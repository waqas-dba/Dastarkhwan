using System.Data.Common;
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
/// BILL-11 alarm-accuracy P2-5: SQLite claim exactly-once.
/// The fallback claim selects the claimable set, then stamps
/// it with chunked ExecuteUpdate — the stamp now carries the
/// same StatementId IS NULL predicate as the PostgreSQL
/// UPDATE…RETURNING claim and verifies the affected count per
/// chunk, so a concurrent claim (canonical vs final:
/// different operation keys, same rows) taking part of the
/// selected set between selection and stamp rolls the loser
/// back whole and re-derives to the winner's outcome instead
/// of double-stamping/double-counting.
///
/// True two-connection concurrency on SQLite serializes on
/// the single-writer lock (and the operation-key unique), so
/// the interleaving that matters — winner stamps land
/// between loser selection and loser stamp — is simulated
/// deterministically with a command interceptor: as the
/// loser's stamp UPDATE is about to execute, a subset is
/// stamped to a pre-seeded winner statement on the same
/// connection/transaction. The loser's predicate then matches
/// fewer rows than selected, the affected-count check throws
/// the retryable race, and the transaction rollback undoes
/// the simulated winner stamp with everything else (the one
/// simulation artifact: in production the winner's commit
/// stands and the loser re-derives past it). What is proven
/// is the predicate + shortfall + rollback + re-derive path:
/// exactly one generated statement, totals footing to the
/// full claimed set, every row stamped to that statement and
/// none to the winner. PostgreSQL needs no seam — its claim
/// is the single UPDATE…WHERE StatementId IS NULL…RETURNING
/// under advisory locks (CommissionStatementPgTests shape);
/// these facts return vacuously on the PG leg.
/// </summary>
public sealed class CommissionClaimRaceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
        { Now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _branchId = Guid.NewGuid();
    private readonly FakeFlags _flags = new();
    private readonly ClaimInterference _interference = new();
    private readonly CommissionStatementService _statements;
    private Guid _episodeId;
    private Guid _winnerStatementId;
    private readonly List<Guid> _accrualIds = new();
    private Guid _adjustmentId;

    public CommissionClaimRaceTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection)
                .AddInterceptors(_interference).Options,
            _tenant, _time);
        _db.Database.EnsureCreated();
        _flags.On.Add(_tenantId);
        _statements = new CommissionStatementService(_db,
            new TestHttpContextAccessor(_actor), _time,
            new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.PlatformCommissionManage,
            }),
            scopeDirectory: null, flags: _flags,
            facts: new EmptyFactsPort(), refundFacts: new EmptyRefundPort());
        SeedScene();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private DateTime T0 => new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>Episode + open Live interval from T0-30d (first
    /// canonical slice [T0-30d, T0) due at T0), three accruals
    /// (30+40+50) and one manual debit (20) claimable on it,
    /// plus a zero-total winner statement the interference
    /// stamps a subset to.</summary>
    private void SeedScene()
    {
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + Guid.NewGuid().ToString("N")[..8],
            Name = "Premium", Status = PlanStatus.Published,
            CreatedAtUtc = T0.AddDays(-400),
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1,
            Name = "v1", MonthlyPrice = 5000, AnnualPrice = 50000,
            Currency = "PKR", Status = PlanStatus.Published,
            CreatedAtUtc = T0.AddDays(-400),
            PublishedAtUtc = T0.AddDays(-400),
            EffectiveAtUtc = T0.AddDays(-400),
        };
        _episodeId = Guid.NewGuid();
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        _db.Subscriptions.Add(new TenantSubscription
        {
            Id = _episodeId, TenantId = _tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = SubscriptionStatus.Active,
            BillingCycle = BillingCycle.Monthly, AgreedPrice = 5000,
            Currency = "PKR", PlanNameSnapshot = "Premium",
            PlanVersionNumber = 1, StartsAtUtc = T0.AddDays(-30),
            CurrentPeriodStartsAtUtc = T0.AddDays(-30),
            CurrentPeriodEndsAtUtc = T0,
        });
        _db.CommissionEnablements.Add(new CommissionEnablement
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, Mode = "Live",
            FromUtc = T0.AddDays(-30), Reason = "seed",
            CreatedBy = _actor, CreatedAtUtc = T0.AddDays(-30),
        });
        foreach (var (daysAgo, commission) in new[] { (10, 30m), (9, 40m), (8, 50m) })
        {
            var accrual = new CommissionAccrual
            {
                Id = Guid.NewGuid(), TenantId = _tenantId,
                BranchId = _branchId, OrderId = Guid.NewGuid(),
                OrderNumber = "DK-R", Channel = "Storefront",
                OrderType = "Delivery", OrderTotal = 1000m,
                Currency = "PKR", RatePercent = 3m,
                RateSource = "PlanVersion",
                CommissionAmount = commission,
                CompletedAtUtc = T0.AddDays(-daysAgo),
                AccruedAtUtc = T0.AddDays(-daysAgo), IsShadow = false,
            };
            _accrualIds.Add(accrual.Id);
            _db.CommissionAccruals.Add(accrual);
        }
        _adjustmentId = Guid.NewGuid();
        _db.CommissionAdjustments.Add(new CommissionAdjustment
        {
            Id = _adjustmentId, TenantId = _tenantId,
            Kind = CommissionAdjustmentKinds.ManualDebit, Amount = 20m,
            Currency = "PKR", Reason = "seed", ActorId = _actor,
            CreatedAtUtc = T0.AddDays(-5),
            IdempotencyKey = "seed-" + Guid.NewGuid().ToString("N"),
        });
        _winnerStatementId = Guid.NewGuid();
        _db.CommissionStatements.Add(new CommissionStatement
        {
            Id = _winnerStatementId, TenantId = _tenantId,
            SubscriptionId = _episodeId, Kind = "Canonical",
            OperationKey = "commission:winner:" + Guid.NewGuid().ToString("N"),
            PeriodStartUtc = T0.AddDays(-60), PeriodEndUtc = T0.AddDays(-30),
            Currency = "PKR", GrossCommission = 0m, ReversalTotal = 0m,
            ManualAdjustmentNet = 0m, PreCreditNetAmount = 0m,
            Status = "Issued", IssuanceState = "NotRequired",
            IssuedAtUtc = T0.AddDays(-30),
        });
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    private async Task AssertSingleStatementFootsToClaimedSetAsync(
        CommissionGenerationResult result)
    {
        var generated = Assert.Single(result.Generated);
        Assert.Equal(120m, generated.GrossCommission);
        Assert.Equal(20m, generated.ManualAdjustmentNet);
        Assert.Equal(140m, generated.PreCreditNetAmount);
        Assert.Equal(3, generated.AccrualCount);
        Assert.Equal(1, generated.AdjustmentCount);
        var accruals = await _db.CommissionAccruals.IgnoreQueryFilters()
            .AsNoTracking().ToListAsync();
        Assert.Equal(3, accruals.Count);
        Assert.All(accruals, a => Assert.Equal(generated.Id, a.StatementId));
        var adjustment = await _db.CommissionAdjustments.IgnoreQueryFilters()
            .AsNoTracking().SingleAsync();
        Assert.Equal(generated.Id, adjustment.StatementId);
        // Winner seed + the one generated statement; no row
        // stands claimed by the winner, no second invoice.
        Assert.Equal(2, await _db.CommissionStatements.IgnoreQueryFilters()
            .CountAsync());
        Assert.Single(await _db.Invoices.IgnoreQueryFilters().ToListAsync());
        // Repeat generation is the existing outcome, not a
        // second claim.
        var repeat = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Empty(repeat.Generated);
        Assert.Equal(2, await _db.CommissionStatements.IgnoreQueryFilters()
            .CountAsync());
    }

    [Fact]
    public async Task AccrualStampShortfall_RollsBackAndRederives_OneStatement()
    {
        if (_testDb.IsPostgres) return; // PG claim is UPDATE…RETURNING.
        // Winner takes the first accrual between loser
        // selection and loser stamp.
        _interference.ArmAccrualStamp(_winnerStatementId,
            new[] { _accrualIds[0] }, T0);

        var result = await _statements.GenerateDueAsync(_tenantId, _actor);

        Assert.True(_interference.Fired);
        Assert.Equal(2, _interference.StampAttempts);
        await AssertSingleStatementFootsToClaimedSetAsync(result);
    }

    [Fact]
    public async Task AdjustmentStampShortfall_RollsBackAndRederives_OneStatement()
    {
        if (_testDb.IsPostgres) return;
        // Accrual leg stamps cleanly; winner takes the manual
        // adjustment before the adjustment stamp — the whole
        // claim (accrual stamps included) must roll back.
        _interference.ArmAdjustmentStamp(_winnerStatementId,
            new[] { _adjustmentId }, T0);

        var result = await _statements.GenerateDueAsync(_tenantId, _actor);

        Assert.True(_interference.Fired);
        Assert.Equal(2, _interference.StampAttempts);
        await AssertSingleStatementFootsToClaimedSetAsync(result);
    }

    [Fact]
    public async Task SqliteBusyOnStamp_RetriesToWinnerOutcome_OneStatement()
    {
        if (_testDb.IsPostgres) return;
        // Single-writer lock refusal (SQLITE_BUSY) on the first
        // stamp attempt is a race loss, not a 500: rollback,
        // re-derive, generate exactly once.
        _interference.ArmBusyOnAccrualStamp();

        var result = await _statements.GenerateDueAsync(_tenantId, _actor);

        Assert.True(_interference.Fired);
        Assert.Equal(2, _interference.StampAttempts);
        await AssertSingleStatementFootsToClaimedSetAsync(result);
    }

    [Fact]
    public async Task PersistentBusyCanonical_CapExhaustion_SurfacesClaimBusy()
    {
        if (_testDb.IsPostgres) return;
        // BILL-11 O4: BUSY on every stamp burns the canonical
        // 1000-iteration cap — exhaustion must surface the
        // honest blocked reason, not a silent no-change, and
        // nothing may stand claimed by the failed attempts.
        _interference.ArmBusyAlwaysOnAccrualStamp();

        var result = await _statements.GenerateDueAsync(_tenantId, _actor);

        Assert.Equal(1000, _interference.StampAttempts);
        Assert.Empty(result.Generated);
        Assert.Equal("subscription.commission_claim_busy",
            result.BlockedReason);
        Assert.All(await _db.CommissionAccruals.IgnoreQueryFilters()
                .AsNoTracking().ToListAsync(),
            a => Assert.Null(a.StatementId));
        Assert.Equal(1, await _db.CommissionStatements
            .IgnoreQueryFilters().CountAsync()); // winner seed only

        // Busy clears: the same pass generates exactly once.
        _interference.Disarm();
        var recovered = await _statements.GenerateDueAsync(_tenantId, _actor);
        Assert.Null(recovered.BlockedReason);
        await AssertSingleStatementFootsToClaimedSetAsync(recovered);
    }

    [Fact]
    public async Task PersistentBusyFinal_Exhaustion_PendingNotPendingFlag()
    {
        if (_testDb.IsPostgres) return;
        // BILL-11 O4: a final whose claim stays BUSY through
        // its attempts is pending blocked on the busy claim —
        // never pending_flag while the flag is on.
        var interval = await _db.CommissionEnablements
            .IgnoreQueryFilters().SingleAsync();
        interval.ToUtc = T0.AddDays(-1);
        interval.ClosedBy = _actor;
        interval.ClosedAtUtc = T0.AddDays(-1);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _interference.ArmBusyAlwaysOnAccrualStamp();

        var result = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: false, reason: null);

        Assert.Equal(3, _interference.StampAttempts);
        Assert.Empty(result.Generated);
        Assert.Equal("pending", result.FinalStatement);
        Assert.Equal("subscription.commission_claim_busy",
            result.BlockedReason);

        _interference.Disarm();
        var recovered = await _statements.GenerateFinalAsync(
            _tenantId, _actor, force: false, reason: null);
        Assert.Equal("issued", recovered.FinalStatement);
        Assert.Null(recovered.BlockedReason);
        Assert.Single(recovered.Generated);
    }

    /// <summary>Deterministic interleaving seam (class doc):
    /// fires once, as the armed stamp UPDATE is about to
    /// execute, either stamping a subset to the winner
    /// statement on the same connection/transaction or
    /// throwing SQLITE_BUSY.</summary>
    private sealed class ClaimInterference : DbCommandInterceptor
    {
        private string? _table;
        private Guid _winnerStatementId;
        private IReadOnlyList<Guid> _ids = Array.Empty<Guid>();
        private DateTime _now;
        private bool _busy;
        private bool _busyAlways;
        public bool Fired { get; private set; }

        /// <summary>Armed-table stamp UPDATE attempts. The
        /// shortfall/busy path rolls back and re-derives, so a
        /// correct claim stamps twice (failed attempt + retry);
        /// the pre-fix stamp overwrote the winner's rows and
        /// stamped once, double-counting silently.</summary>
        public int StampAttempts { get; private set; }

        public void ArmAccrualStamp(Guid winner, IReadOnlyList<Guid> ids,
            DateTime now) => Arm("SUB_CommissionAccruals", winner, ids, now);
        public void ArmAdjustmentStamp(Guid winner, IReadOnlyList<Guid> ids,
            DateTime now) => Arm("SUB_CommissionAdjustments", winner, ids, now);
        public void ArmBusyOnAccrualStamp()
        {
            _table = "SUB_CommissionAccruals";
            _busy = true;
        }

        /// <summary>Persistent BUSY (BILL-11 O4): every stamp
        /// attempt refuses until Disarm.</summary>
        public void ArmBusyAlwaysOnAccrualStamp()
        {
            _table = "SUB_CommissionAccruals";
            _busyAlways = true;
        }

        public void Disarm()
        {
            _table = null;
            _busy = false;
            _busyAlways = false;
        }

        private void Arm(string table, Guid winner,
            IReadOnlyList<Guid> ids, DateTime now)
        {
            _table = table;
            _winnerStatementId = winner;
            _ids = ids;
            _now = now;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (_table is not null
                && command.CommandText.Contains("UPDATE", StringComparison.Ordinal)
                && command.CommandText.Contains(_table, StringComparison.Ordinal)
                && command.CommandText.Contains("StatementId", StringComparison.Ordinal))
            {
                StampAttempts++;
                if (_busyAlways)
                    throw new SqliteException("database is locked", 5, 5);
                if (Fired)
                    return base.NonQueryExecutingAsync(
                        command, eventData, result, cancellationToken);
                Fired = true;
                if (_busy)
                    throw new SqliteException("database is locked", 5, 5);
                using var stamp = command.Connection!.CreateCommand();
                stamp.Transaction = command.Transaction;
                var idParams = string.Join(", ",
                    _ids.Select((_, i) => $"@id{i}"));
                stamp.CommandText =
                    $"UPDATE \"{_table}\" SET \"StatementId\" = @winner, "
                    + $"\"StatementedAtUtc\" = @now WHERE \"Id\" IN ({idParams})";
                AddParam(stamp, "@winner", _winnerStatementId);
                AddParam(stamp, "@now", _now);
                for (var i = 0; i < _ids.Count; i++)
                    AddParam(stamp, $"@id{i}", _ids[i]);
                stamp.ExecuteNonQuery();
            }
            return base.NonQueryExecutingAsync(
                command, eventData, result, cancellationToken);
        }

        private static void AddParam(DbCommand command, string name,
            object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }

    private sealed class EmptyFactsPort : ICommissionOrderFactsPort
    {
        public Task<CommissionOrderFacts?> GetAsync(Guid orderId,
            CancellationToken ct = default)
            => Task.FromResult<CommissionOrderFacts?>(null);
        public Task<CommissionOrderFactsPage> ListCompletedAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc,
            Guid? afterOrderId, int take, CancellationToken ct = default)
            => Task.FromResult(new CommissionOrderFactsPage(
                Array.Empty<CommissionOrderFacts>(), null, null, 0));
        public Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
            DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
            => Task.FromResult(new CommissionOrderFactsPage(
                Array.Empty<CommissionOrderFacts>(), null, null, 0));
    }

    private sealed class EmptyRefundPort : ICommissionRefundFactsPort
    {
        public Task<IReadOnlyList<CommissionRefundFacts>> GetForOrderAsync(
            Guid orderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CommissionRefundFacts>>(
                Array.Empty<CommissionRefundFacts>());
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
        public HashSet<Guid> On { get; } = new();
        public Task<bool> IsEnabledAsync(string key, Guid tenantId,
            CancellationToken ct = default)
            => Task.FromResult(key == KnownFeatureFlags.SubscriptionCommission
                && On.Contains(tenantId));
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
