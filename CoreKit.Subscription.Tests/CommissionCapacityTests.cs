using System.Data.Common;
using System.Diagnostics;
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
using Xunit.Abstractions;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// BILL-11 capacity evidence (BILL-02 §15): seeded-volume
/// statement generation. Direct accrual-row seeding (labelled
/// synthetic — the accrual write path is proven elsewhere;
/// this leg proves the claim/generation read-write shape at
/// volume): every tenant has a Live interval + episode whose
/// first canonical slice is due, N unstatemented accruals
/// inside it, and generate-due runs for all tenants through
/// the public statement service. Assertions: one statement
/// per tenant footing exactly, and per-tenant query count
/// bounded independent of orders per statement (set-based
/// claim — a tenant with 10x accruals costs ~the same number
/// of queries as a small tenant, counted by a command
/// interceptor). Always-on variant: 20 tenants × 300 accruals
/// (10/day × 30d) + one 3,000-accrual tenant. Manual variant
/// (env BILL11_CAPACITY=1, trait Category=CapacityManual —
/// run on throwaway PG with COREKIT_REQUIRE_POSTGRES=1):
/// 100 tenants × 900 accruals (30/day × 30d = 90,000 rows),
/// timed seeding + generation, plus EXPLAIN (no ANALYZE) of
/// the claim predicate, accrual order lookup and queue-count
/// derivations after ANALYZE for realistic planner stats.
/// Numbers are sandbox/synthetic evidence, reported as such.
/// </summary>
public sealed class CommissionCapacityTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly CountingInterceptor _counter = new();
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
        { Now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeDirectory _directory = new();
    private readonly ITestOutputHelper _output;

    public CommissionCapacityTests(ITestOutputHelper output)
    {
        _output = output;
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection)
                .AddInterceptors(_counter).Options,
            _tenant, _time);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        _testDb.Dispose();
    }

    private DateTime T0 => new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    private CommissionStatementService Statements() => new(
        _db, new TestHttpContextAccessor(_actor), _time,
        new FakeSubscriptionPermissionChecker(allowed: new[]
        {
            SubscriptionPermissionNames.PlatformCommissionManage,
        }),
        _directory, new AllOnFlags(), new EmptyFactsPort(),
        new EmptyRefundPort());

    /// <summary>Direct row seeding (synthetic): shared plan,
    /// per-tenant episode + Live interval from T0-31d (first
    /// canonical slice [T0-31d, T0-1d) due at T0) and
    /// accrualsPerTenant accruals spread across the slice.</summary>
    private List<Guid> Seed(int tenants, int accrualsPerTenant)
    {
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "CAP" + Guid.NewGuid().ToString("N")[..6],
            Name = "Capacity", Status = PlanStatus.Published,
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
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        var start = T0.AddDays(-31);
        var tenantIds = new List<Guid>();
        for (var t = 0; t < tenants; t++)
        {
            var tenantId = Guid.NewGuid();
            tenantIds.Add(tenantId);
            _directory.Tenants.Add(tenantId);
            _db.Subscriptions.Add(new TenantSubscription
            {
                Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
                PlanVersionId = version.Id, Status = SubscriptionStatus.Active,
                BillingCycle = BillingCycle.Monthly, AgreedPrice = 5000,
                Currency = "PKR", PlanNameSnapshot = "Capacity",
                PlanVersionNumber = 1, StartsAtUtc = start,
                CurrentPeriodStartsAtUtc = start,
                CurrentPeriodEndsAtUtc = start.AddDays(30),
            });
            _db.CommissionEnablements.Add(new CommissionEnablement
            {
                Id = Guid.NewGuid(), TenantId = tenantId, Mode = "Live",
                FromUtc = start, Reason = "capacity seed",
                CreatedBy = _actor, CreatedAtUtc = start,
            });
        }
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var step = TimeSpan.FromDays(30).Ticks / accrualsPerTenant;
        foreach (var tenantId in tenantIds)
        {
            var branchId = Guid.NewGuid();
            var batch = new List<CommissionAccrual>(accrualsPerTenant);
            for (var i = 0; i < accrualsPerTenant; i++)
            {
                var completed = start.AddTicks(step * i);
                batch.Add(new CommissionAccrual
                {
                    Id = Guid.NewGuid(), TenantId = tenantId,
                    BranchId = branchId, OrderId = Guid.NewGuid(),
                    OrderNumber = "CAP-" + i, Channel = "Storefront",
                    OrderType = "Delivery", OrderTotal = 1000m,
                    Currency = "PKR", RatePercent = 3m,
                    RateSource = "PlanVersion", CommissionAmount = 30m,
                    CompletedAtUtc = completed, AccruedAtUtc = completed,
                });
            }
            _db.CommissionAccruals.AddRange(batch);
            _db.SaveChanges();
            _db.ChangeTracker.Clear();
        }
        return tenantIds;
    }

    private async Task<List<(Guid TenantId, int Queries, long Ms)>>
        GenerateAllAsync(IReadOnlyList<Guid> tenantIds, int accrualsPerTenant)
    {
        var service = Statements();
        var results = new List<(Guid, int, long)>();
        foreach (var tenantId in tenantIds)
        {
            var queriesBefore = _counter.Count;
            var watch = Stopwatch.StartNew();
            var result = await service.GenerateDueAsync(
                tenantId, new CommissionGenerateDueRequest());
            watch.Stop();
            Assert.True(result.IsSuccess, result.Failure?.Message);
            Assert.True(result.Value!.Generated.Count == 1,
                $"expected 1 generated, got {result.Value.Generated.Count}; "
                + $"blocked={result.Value.BlockedReason} "
                + $"existing={result.Value.Existing.Count} "
                + $"skippedZero={result.Value.SkippedZeroCount}");
            var generated = result.Value.Generated[0];
            Assert.Equal(accrualsPerTenant, generated.AccrualCount);
            Assert.Equal(accrualsPerTenant * 30m, generated.GrossCommission);
            results.Add((tenantId, _counter.Count - queriesBefore,
                watch.ElapsedMilliseconds));
        }
        return results;
    }

    [Fact]
    public async Task Capacity_20Tenants_QueryCountBoundedIndependentOfOrders()
    {
        var small = Seed(20, 300);
        var big = Seed(1, 3000);
        var smallResults = await GenerateAllAsync(small, 300);
        var bigResults = await GenerateAllAsync(big, 3000);

        var smallMaxQueries = smallResults.Max(x => x.Queries);
        var bigQueries = bigResults[0].Queries;
        _output.WriteLine(
            $"20x300: queries/tenant min={smallResults.Min(x => x.Queries)} "
            + $"max={smallMaxQueries}, totalMs={smallResults.Sum(x => x.Ms)}; "
            + $"1x3000: queries={bigQueries}, ms={bigResults[0].Ms}; "
            + $"provider={_db.Database.ProviderName}");
        // Set-based claim: 10x orders must not multiply queries.
        Assert.True(bigQueries <= smallMaxQueries + 10,
            $"big tenant queries {bigQueries} vs small max {smallMaxQueries}");
        Assert.True(smallMaxQueries <= 80,
            $"per-tenant query bound exceeded: {smallMaxQueries}");
        Assert.Equal(21, await _db.CommissionStatements
            .IgnoreQueryFilters().CountAsync());
        Assert.Equal(0, await _db.CommissionAccruals
            .IgnoreQueryFilters()
            .CountAsync(x => x.StatementId == null && !x.IsShadow));
    }

    [Fact]
    [Trait("Category", "CapacityManual")]
    public async Task CapacityManual_100Tenants30Days_TimedWithExplain()
    {
        if (Environment.GetEnvironmentVariable("BILL11_CAPACITY") != "1")
        {
            _output.WriteLine(
                "Skipped: set BILL11_CAPACITY=1 (throwaway PG + "
                + "COREKIT_REQUIRE_POSTGRES=1) to run the 100x30 leg.");
            return;
        }
        var seedWatch = Stopwatch.StartNew();
        var tenants = Seed(100, 900);
        seedWatch.Stop();
        _output.WriteLine(
            $"seeded 100 tenants x 900 accruals (90,000 rows) in "
            + $"{seedWatch.ElapsedMilliseconds} ms; "
            + $"provider={_db.Database.ProviderName}");

        if (_db.Database.ProviderName
            == "Npgsql.EntityFrameworkCore.PostgreSQL")
            await ExplainLegsAsync(tenants[0]);

        var watch = Stopwatch.StartNew();
        var results = await GenerateAllAsync(tenants, 900);
        watch.Stop();
        _output.WriteLine(
            $"generate-due 100 tenants: total {watch.ElapsedMilliseconds} ms, "
            + $"per-tenant ms min={results.Min(x => x.Ms)} "
            + $"max={results.Max(x => x.Ms)} "
            + $"avg={results.Average(x => x.Ms):F1}; "
            + $"queries/tenant min={results.Min(x => x.Queries)} "
            + $"max={results.Max(x => x.Queries)} "
            + $"total={results.Sum(x => x.Queries)}");
        Assert.True(results.Max(x => x.Queries) <= 80);
        Assert.Equal(100, await _db.CommissionStatements
            .IgnoreQueryFilters().CountAsync());
    }

    /// <summary>EXPLAIN (never ANALYZE) of the three hot
    /// predicates against the seeded volume, after ANALYZE so
    /// planner statistics are realistic. SQL mirrors the EF /
    /// claim predicates (claim UPDATE from
    /// CommissionStatementEngine.ClaimRowsAsync; order lookup
    /// from the accrual/exception existence checks; queue
    /// counts from CommissionQueueCountsAsync +
    /// PendingFinalIntervals first leg).</summary>
    private async Task ExplainLegsAsync(Guid tenantId)
    {
        await _db.Database.ExecuteSqlRawAsync(
            "ANALYZE subscription.\"SUB_CommissionAccruals\"");
        await _db.Database.ExecuteSqlRawAsync(
            "ANALYZE subscription.\"SUB_CommissionExceptions\"");
        await _db.Database.ExecuteSqlRawAsync(
            "ANALYZE subscription.\"SUB_CommissionEnablements\"");
        var orderId = await _db.CommissionAccruals.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId)
            .Select(x => x.OrderId).FirstAsync();
        var start = T0.AddDays(-31);
        var end = T0.AddDays(-1);
        var legs = new (string Name, FormattableString Sql)[]
        {
            ("claim predicate (UPDATE .. WHERE)",
                $"""
                EXPLAIN UPDATE subscription."SUB_CommissionAccruals"
                SET "StatementId" = {Guid.NewGuid()}
                WHERE "TenantId" = {tenantId} AND "IsShadow" = false
                  AND "StatementId" IS NULL AND "Currency" = 'PKR'
                  AND "CompletedAtUtc" >= {start}
                  AND "CompletedAtUtc" < {end}
                """),
            ("accrual order lookup",
                $"""
                EXPLAIN SELECT "Id" FROM subscription."SUB_CommissionAccruals"
                WHERE "OrderId" = {orderId}
                """),
            ("queue-counts open exceptions",
                $"""
                EXPLAIN SELECT count(*) FROM subscription."SUB_CommissionExceptions"
                WHERE "Status" = 'Open'
                """),
            ("queue-counts pending-final derivation (accrual leg)",
                $"""
                EXPLAIN SELECT count(*) FROM subscription."SUB_CommissionEnablements" x
                WHERE x."Mode" = 'Live' AND x."ToUtc" IS NOT NULL
                  AND EXISTS (
                    SELECT 1 FROM subscription."SUB_CommissionAccruals" a
                    WHERE a."TenantId" = x."TenantId" AND a."IsShadow" = false
                      AND a."StatementId" IS NULL AND a."Currency" = 'PKR'
                      AND a."CompletedAtUtc" >= x."FromUtc"
                      AND a."CompletedAtUtc" < x."ToUtc")
                """),
        };
        foreach (var (name, sql) in legs)
        {
            var lines = await _db.Database
                .SqlQuery<string>(sql).ToListAsync();
            _output.WriteLine($"EXPLAIN {name}:");
            foreach (var line in lines) _output.WriteLine("  " + line);
        }
    }

    private sealed class CountingInterceptor : DbCommandInterceptor
    {
        public int Count;
        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref Count);
            return base.ReaderExecuting(command, eventData, result);
        }
        public override ValueTask<InterceptionResult<DbDataReader>>
            ReaderExecutingAsync(DbCommand command,
                CommandEventData eventData,
                InterceptionResult<DbDataReader> result,
                CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return base.ReaderExecutingAsync(
                command, eventData, result, cancellationToken);
        }
        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result)
        {
            Interlocked.Increment(ref Count);
            return base.ScalarExecuting(command, eventData, result);
        }
        public override ValueTask<InterceptionResult<object>>
            ScalarExecutingAsync(DbCommand command,
                CommandEventData eventData,
                InterceptionResult<object> result,
                CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return base.ScalarExecutingAsync(
                command, eventData, result, cancellationToken);
        }
        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Interlocked.Increment(ref Count);
            return base.NonQueryExecuting(command, eventData, result);
        }
        public override ValueTask<InterceptionResult<int>>
            NonQueryExecutingAsync(DbCommand command,
                CommandEventData eventData,
                InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return base.NonQueryExecutingAsync(
                command, eventData, result, cancellationToken);
        }
    }

    private sealed class FakeDirectory : ICommissionScopeDirectory
    {
        public HashSet<Guid> Tenants { get; } = new();
        public Task<bool> TenantExistsAsync(Guid tenantId,
            CancellationToken ct = default)
            => Task.FromResult(Tenants.Contains(tenantId));
        public Task<bool> BranchBelongsToTenantAsync(Guid tenantId,
            Guid branchId, CancellationToken ct = default)
            => Task.FromResult(true);
    }

    private sealed class AllOnFlags : IFeatureFlagEvaluator
    {
        public Task<bool> IsEnabledAsync(string key, Guid tenantId,
            CancellationToken ct = default) => Task.FromResult(true);
        public Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new EvaluatedFeatureFlagsDto(tenantId,
                "Test", 0, new Dictionary<string, bool>()));
    }

    private sealed class EmptyFactsPort : ICommissionOrderFactsPort
    {
        private static readonly CommissionOrderFactsPage Empty =
            new(Array.Empty<CommissionOrderFacts>(), null, null, 0);
        public Task<CommissionOrderFacts?> GetAsync(Guid orderId,
            CancellationToken ct = default)
            => Task.FromResult<CommissionOrderFacts?>(null);
        public Task<CommissionOrderFactsPage> ListCompletedAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc,
            Guid? afterOrderId, int take, CancellationToken ct = default)
            => Task.FromResult(Empty);
        public Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
            DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
            => Task.FromResult(Empty);
    }

    private sealed class EmptyRefundPort : ICommissionRefundFactsPort
    {
        private static readonly CommissionRefundFactsPage Empty =
            new(Array.Empty<CommissionRefundFacts>(), null, null, 0);
        public Task<IReadOnlyList<CommissionRefundFacts>> GetForOrderAsync(
            Guid orderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CommissionRefundFacts>>(
                Array.Empty<CommissionRefundFacts>());
        public Task<CommissionRefundFactsPage> ListRefundsAsync(
            DateTime fromUtc, DateTime? afterRefundedAtUtc,
            Guid? afterOrderPaymentId, int take,
            CancellationToken ct = default)
            => Task.FromResult(Empty);
        public Task<CommissionRefundFactsPage> ListRefundsForTenantAsync(
            Guid tenantId, DateTime fromUtc,
            DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
            int take, CancellationToken ct = default)
            => Task.FromResult(Empty);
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
        private sealed class Restore(TestTenant tenant, Guid? previous)
            : IDisposable
        {
            public void Dispose() => tenant.Id = previous;
        }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
