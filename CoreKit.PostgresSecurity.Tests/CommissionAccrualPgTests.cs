using System.Reflection;
using System.Security.Claims;
using CoreKit.Catalog.Contracts;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using CoreKit.PostgresSecurity.Tests.Support;
using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// BILL-04 fix cycle (P1-3): committed PostgreSQL proofs for the
/// commission accrual protocol that SQLite cannot arbitrate —
/// waive-vs-sweep and recover-vs-waive races under the per-order
/// advisory lock, same-timestamp Guid keyset paging over the real
/// Orders facts reader (purged history head included), the
/// completion hook + sweep over real Orders rows, RLS legs for
/// the four BILL-04 tables, and the migration Down refusal.
/// Env-gated exactly like the rest of this suite
/// (ConnectionStrings__Default + COREKIT_REQUIRE_POSTGRES, see
/// PostgresGate): no server = loud NOT EXECUTED, never a vacuous
/// pass. Contexts here connect as the owner (superuser in CI),
/// which is the system-scope equivalent for the service legs;
/// the RLS legs run as dastarkhwan_app through AsAppAsync.
/// The facts-port adapter below mirrors the Integration bridge's
/// mapping (that project is not referenced by this suite); the
/// reader, processor, billing service and OrderService under
/// test are the production classes over real migrated tables.
/// </summary>
public sealed class CommissionAccrualPgTests : PgSecurityTestBase
{
    private static readonly DateTime EnableFrom = new(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime CompletedAt = new(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTimeOffset FixedNow =
        new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
    private readonly Flags _flags = new();

    // ------------------------------------------------------------------
    // Races: exactly one terminal fact, never a 500
    // ------------------------------------------------------------------

    [Fact]
    public async Task WaiveVsSweepRace_ExactlyOneTerminalFact_NeverThrows()
    {
        RequireAvailable();
        await SeedEnablementAsync();
        await SeedPlatformRateAsync();
        for (var round = 0; round < 5; round++)
        {
            var orderId = Guid.NewGuid();
            await InsertOrderAsync(orderId, SeedData.TenantA, CompletedAt.AddMinutes(round));
            // Open exception in the queue (rate now resolves, so
            // the sweep retry leg can accrue it) racing the waive.
            var exceptionId = await InsertOpenExceptionAsync(orderId, SeedData.TenantA,
                CompletedAt.AddMinutes(round));

            using var gate = new ManualResetEventSlim(false);
            var waive = Task.Run(async () =>
            {
                gate.Wait();
                return await Billing().WaiveExceptionAsync(exceptionId,
                    new WaiveCommissionExceptionRequest("race waive"));
            });
            var sweep = Task.Run(async () =>
            {
                gate.Wait();
                return await Processor().SweepAsync();
            });
            gate.Set();
            var waiveResult = await waive;
            var sweepResult = await sweep;

            Assert.Equal(0, sweepResult.Errors);
            var (accruals, status, kind) = await TerminalStateAsync(orderId);
            if (accruals == 1)
            {
                // Sweep won: exception healed, waiver did not take.
                // The waive either found the accrual standing beside
                // the still-open exception and auto-closed it
                // (success, ResolvedByAccrual), or arrived after the
                // sweep had already closed the exception and was
                // refused 409 — the RecoverVsWaiveRace shape. Both
                // are clean exactly-one-terminal-fact outcomes;
                // asserting unconditional waive success raced the
                // sweep's close and flaked CI (test-postgres-security).
                Assert.Equal("Resolved", status);
                Assert.Contains(kind, new[] { "EffectiveRate", "ResolvedByAccrual" });
                Assert.True(waiveResult.IsSuccess
                    || waiveResult.Failure!.Code == "subscription.commission_exception_closed",
                    waiveResult.Failure?.Message);
            }
            else
            {
                Assert.Equal(0, accruals);
                Assert.Equal("Waived", status);
                Assert.True(waiveResult.IsSuccess, waiveResult.Failure?.Message);
            }
        }
    }

    [Fact]
    public async Task RecoverVsWaiveRace_ExactlyOneTerminalFact_LoserRefusedCleanly()
    {
        RequireAvailable();
        await SeedEnablementAsync();
        await SeedPlatformRateAsync();
        for (var round = 0; round < 5; round++)
        {
            var orderId = Guid.NewGuid();
            // CurrencyMismatch would be waive-only; use a missing
            // branch fact via USD-free path instead: open the
            // exception before the rate exists is impossible now,
            // so seed the open exception row directly (operator
            // queue state) and race the two closing acts.
            await InsertOrderAsync(orderId, SeedData.TenantA, CompletedAt.AddMinutes(round));
            var exceptionId = await InsertOpenExceptionAsync(orderId, SeedData.TenantA,
                CompletedAt.AddMinutes(round));

            using var gate = new ManualResetEventSlim(false);
            var recover = Task.Run(async () =>
            {
                gate.Wait();
                return await Billing().RecoverExceptionAsync(exceptionId,
                    new RecoverCommissionExceptionRequest(
                        $"race-{round}", "race recover", 5m));
            });
            var waive = Task.Run(async () =>
            {
                gate.Wait();
                return await Billing().WaiveExceptionAsync(exceptionId,
                    new WaiveCommissionExceptionRequest("race waive"));
            });
            gate.Set();
            var recoverResult = await recover;
            var waiveResult = await waive;

            var (accruals, status, _) = await TerminalStateAsync(orderId);
            if (accruals == 1)
            {
                Assert.Equal("Resolved", status);
                Assert.True(recoverResult.IsSuccess, recoverResult.Failure?.Message);
                // Waive either auto-closed against the standing
                // accrual (success, Resolved) or was refused 409.
                Assert.True(waiveResult.IsSuccess
                    || waiveResult.Failure!.Code == "subscription.commission_exception_closed",
                    waiveResult.Failure?.Message);
            }
            else
            {
                Assert.Equal(0, accruals);
                Assert.Equal("Waived", status);
                Assert.True(waiveResult.IsSuccess, waiveResult.Failure?.Message);
                Assert.False(recoverResult.IsSuccess);
                Assert.Equal("subscription.commission_exception_closed",
                    recoverResult.Failure!.Code);
            }
        }
    }

    /// <summary>
    /// BILL-05 fix cycle P2, deterministic waiter proof: an
    /// accrual-creation transaction holds the per-order advisory
    /// lock and inserts the accrual without touching the open
    /// exception row (the accrual+open-exception anomaly shape),
    /// while the waive blocks on the lock. Under REPEATABLE READ
    /// the waive's snapshot is taken at its lock statement —
    /// before the creator commits — so it would read "exception
    /// Open, no accrual", commit Waived beside the standing
    /// accrual, and audit a waiver that contradicts the money.
    /// No row-version conflict saves it: the creator never
    /// updated the exception row. The waive leg therefore runs
    /// READ COMMITTED (refund-leg precedent): its reads after
    /// the lock wait see the committed accrual, heal the
    /// exception to ResolvedByAccrual, and audit truthfully
    /// that the waiver did not take effect. Exactly one live
    /// fact stands.
    /// </summary>
    [Fact]
    public async Task WaiveWaiter_AccrualCommitsDuringLockWait_HealsNotWaives()
    {
        RequireAvailable();
        var orderId = Guid.NewGuid();
        await InsertOrderAsync(orderId, SeedData.TenantA, CompletedAt);
        var exceptionId = await InsertOpenExceptionAsync(
            orderId, SeedData.TenantA, CompletedAt);

        await using var creator = await Db!.OpenOwnerAsync();
        await using var creatorTx = await creator.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))",
            creator, creatorTx))
        {
            lockCommand.Parameters.AddWithValue(
                "key", $"commission:order:{orderId:N}");
            await lockCommand.ExecuteNonQueryAsync();
        }
        await using (var insert = new NpgsqlCommand(
            AccrualSql(orderId, SeedData.TenantA), creator, creatorTx))
            await insert.ExecuteNonQueryAsync();

        var waive = Task.Run(() => Billing().WaiveExceptionAsync(exceptionId,
            new WaiveCommissionExceptionRequest("race waive")));

        // Prove the waive is genuinely the lock waiter (its
        // transaction/snapshot started before the creator
        // commits), not a late arrival that would heal under
        // either isolation level.
        var blocked = false;
        for (var i = 0; i < 200 && !blocked; i++)
        {
            await using var probe = await Db.OpenOwnerAsync();
            await using var probeCommand = new NpgsqlCommand(
                "SELECT count(*) FROM pg_locks "
                + "WHERE locktype = 'advisory' AND NOT granted", probe);
            blocked = (long)(await probeCommand.ExecuteScalarAsync())! >= 1;
            if (!blocked) await Task.Delay(50);
        }
        Assert.True(blocked, "waive never blocked on the per-order advisory lock");

        await creatorTx.CommitAsync();
        var waiveResult = await waive;

        Assert.True(waiveResult.IsSuccess, waiveResult.Failure?.Message);
        Assert.Equal("Resolved", waiveResult.Value!.Status);
        Assert.Equal("ResolvedByAccrual", waiveResult.Value.ResolutionKind);
        var (accruals, status, kind) = await TerminalStateAsync(orderId);
        Assert.Equal(1, accruals);
        Assert.Equal("Resolved", status);
        Assert.Equal("ResolvedByAccrual", kind);

        await using var sub = SubContext();
        var audits = await sub.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.EntityId == exceptionId.ToString("N"))
            .ToListAsync();
        var audit = Assert.Single(audits);
        Assert.Equal("commission.exception_auto_closed", audit.Operation);
        Assert.Contains("not waived", audit.Reason);
    }

    // ------------------------------------------------------------------
    // Real Orders reader: keyset paging + purged head
    // ------------------------------------------------------------------

    [Fact]
    public async Task Reader_SameTimestampGuidKeyset_OverOnePage_PurgedHeadAdvances()
    {
        RequireAvailable();
        var purgedAt = CompletedAt;
        var realAt = CompletedAt.AddHours(1);
        var realIds = new List<Guid>();
        var sql = new System.Text.StringBuilder();
        // 250 purged completions (history, order gone) at one
        // instant, then 250 real orders completed at one later
        // instant: paging must walk history positions, not fact
        // rows. History FKs to Orders, so orphaned history is
        // what a replica-role/manual purge leaves behind; the
        // reader must not stall on it however it arose.
        var purgedIds = new List<Guid>();
        for (var i = 0; i < 250; i++)
        {
            var purgedId = Guid.NewGuid();
            purgedIds.Add(purgedId);
            sql.Append(OrderSql(purgedId, SeedData.TenantA, "Completed", "HandedOver"));
            sql.Append(HistorySql(purgedId, purgedAt));
        }
        sql.Append("SET session_replication_role = replica;");
        sql.Append("DELETE FROM orders.\"ORD_Orders\" WHERE \"Id\" IN ("
            + string.Join(",", purgedIds.Select(x => $"'{x}'")) + ");");
        sql.Append("SET session_replication_role = origin;");
        for (var i = 0; i < 250; i++)
        {
            var orderId = Guid.NewGuid();
            realIds.Add(orderId);
            sql.Append(OrderSql(orderId, SeedData.TenantA, "Completed", "HandedOver"));
            sql.Append(HistorySql(orderId, realAt));
        }
        await OwnerSqlAsync(sql.ToString());

        await using var orders = OrdersContext();
        var reader = new OrderCommissionFactsReader(orders);
        var seen = new List<Guid>();
        DateTime? afterTs = null;
        Guid? afterId = null;
        var pages = 0;
        while (true)
        {
            var page = await reader.ListCompletedCommissionFactsAsync(
                purgedAt, afterTs, afterId, 200);
            pages++;
            if (pages == 1)
            {
                // Whole first page purged: zero facts, full history
                // page, position still advances.
                Assert.Equal(200, page.HistoryCount);
                Assert.Empty(page.Rows);
                Assert.Equal(purgedAt, page.LastCompletedAtUtc);
                Assert.NotNull(page.LastOrderId);
            }
            seen.AddRange(page.Rows.Select(x => x.OrderId));
            if (page.HistoryCount < 200) break;
            afterTs = page.LastCompletedAtUtc;
            afterId = page.LastOrderId;
            Assert.True(pages < 10, "keyset paging did not terminate");
        }
        Assert.Equal(3, pages); // 200 + 200 + 100 history rows
        Assert.Equal(250, seen.Count);
        Assert.Equal(realIds.ToHashSet(), seen.ToHashSet());
        // Same-timestamp order is the database uuid order
        // (canonical "N" ordinal), strictly increasing, no dupes.
        var ordered = seen.Select(x => x.ToString("N")).ToList();
        Assert.Equal(ordered.OrderBy(x => x, StringComparer.Ordinal), ordered);
    }

    // ------------------------------------------------------------------
    // Completion hook + sweep over real Orders
    // ------------------------------------------------------------------

    [Fact]
    public async Task CompletionHook_AccruesOnTransition_FlagOffDefers_SweepCatchUp()
    {
        RequireAvailable();
        await SeedEnablementAsync();
        await SeedPlatformRateAsync();

        // Flag on: TransitionAsync to Completed fires the hook,
        // which reads real Orders facts and accrues 3% of 1000.
        var orderId = Guid.NewGuid();
        await InsertOrderAsync(orderId, SeedData.TenantA, completedAt: null,
            status: "Ready", fulfillment: "HandedOver", total: 1000m);
        var transition = await OrderService().TransitionAsync(orderId,
            new OrderTransitionRequest(OrderStatus.Completed));
        Assert.True(transition.IsSuccess, transition.Failure?.Message);
        var (accruals, _, _) = await TerminalStateAsync(orderId);
        Assert.Equal(1, accruals);
        await using (var sub = SubContext())
        {
            var accrual = await sub.CommissionAccruals.IgnoreQueryFilters()
                .SingleAsync(x => x.OrderId == orderId);
            Assert.Equal(30m, accrual.CommissionAmount);
            Assert.Equal(1000m, accrual.OrderTotal);
            Assert.False(accrual.IsShadow);
        }
        await using (var orders = OrdersContext())
        {
            var facts = await new OrderCommissionFactsReader(orders)
                .GetCommissionFactsAsync(orderId);
            Assert.NotNull(facts);
            Assert.NotNull(facts!.CompletedAtUtc);
            Assert.Equal(1000m, facts.Total);
        }

        // Flag off: completion stands, no accrual (deferred, not
        // forgiven); flag back on, the sweep over real completion
        // history catch-up accrues exactly once.
        _flags.On = false;
        var deferredId = Guid.NewGuid();
        await InsertOrderAsync(deferredId, SeedData.TenantA, completedAt: null,
            status: "Ready", fulfillment: "HandedOver", total: 2000m);
        var deferredTransition = await OrderService().TransitionAsync(deferredId,
            new OrderTransitionRequest(OrderStatus.Completed));
        Assert.True(deferredTransition.IsSuccess, deferredTransition.Failure?.Message);
        Assert.Equal(0, (await TerminalStateAsync(deferredId)).Accruals);

        _flags.On = true;
        var sweep = await Processor().SweepAsync();
        Assert.Equal(0, sweep.Errors);
        Assert.Equal(1, (await TerminalStateAsync(deferredId)).Accruals);
        var again = await Processor().SweepAsync();
        Assert.Equal(0, again.NewWork);
        Assert.Equal(1, (await TerminalStateAsync(deferredId)).Accruals);
    }

    // ------------------------------------------------------------------
    // RLS legs for the BILL-04 tables
    // ------------------------------------------------------------------

    [Fact]
    public async Task CommissionTables_RlsLegs_TenantPlatformSystem()
    {
        RequireAvailable();
        await SeedEnablementAsync();
        await SeedEnablementAsync(SeedData.TenantB);
        var orderA = Guid.NewGuid();
        var orderB = Guid.NewGuid();
        await OwnerSqlAsync(
            AccrualSql(orderA, SeedData.TenantA) + AccrualSql(orderB, SeedData.TenantB)
            + ExceptionSql(Guid.NewGuid(), SeedData.TenantA)
            + ExceptionSql(Guid.NewGuid(), SeedData.TenantB)
            + "INSERT INTO subscription.\"SUB_CommissionSyncStates\" "
            + "(\"Stream\",\"LastTimestampUtc\",\"LastId\",\"UpdatedAtUtc\",\"LastBatchCount\") "
            + $"VALUES ('completed-orders',TIMESTAMPTZ '2026-12-24 10:00:00+00','{orderA}',"
            + "TIMESTAMPTZ '2026-12-25 10:00:00+00',1);");

        // Tenant A sees only its own rows on all three tenant
        // tables, and no sync state at all.
        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(1, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionAccruals\""));
            Assert.Equal(0, await CountAsync(c, t,
                $"SELECT count(*) FROM subscription.\"SUB_CommissionAccruals\" WHERE \"TenantId\" = '{SeedData.TenantB}'"));
            Assert.Equal(1, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionEnablements\""));
            Assert.Equal(1, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionExceptions\""));
            Assert.Equal(0, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionSyncStates\""));
            // Tenant write legs: update/delete filter to zero rows.
            Assert.Equal(0, await ExecAsync(c, t,
                "UPDATE subscription.\"SUB_CommissionAccruals\" SET \"CommissionAmount\" = 999"));
            Assert.Equal(0, await ExecAsync(c, t,
                "DELETE FROM subscription.\"SUB_CommissionExceptions\""));
        }, tenant: SeedData.TenantA);

        // Tenant insert is refused by policy (42501).
        var insertRefused = await Assert.ThrowsAsync<PostgresException>(() =>
            AsAppAsync(async (c, t) =>
            {
                await ExecAsync(c, t, AccrualSql(Guid.NewGuid(), SeedData.TenantA));
            }, tenant: SeedData.TenantA));
        Assert.Equal("42501", insertRefused.SqlState);

        // No context: fail closed everywhere.
        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(0, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionAccruals\""));
            Assert.Equal(0, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionSyncStates\""));
        });

        // Platform reads both tenants, writes exceptions, but has
        // no sync-state path.
        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(2, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionAccruals\""));
            Assert.Equal(0, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionSyncStates\""));
            Assert.Equal(1, await ExecAsync(c, t,
                ExceptionSql(Guid.NewGuid(), SeedData.TenantB)));
        }, platform: true);

        // System reads/writes sync state and accruals.
        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(1, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionSyncStates\""));
            Assert.Equal(1, await ExecAsync(c, t,
                "INSERT INTO subscription.\"SUB_CommissionSyncStates\" "
                + "(\"Stream\",\"UpdatedAtUtc\",\"LastBatchCount\") "
                + "VALUES ('completed-orders-lookback',TIMESTAMPTZ '2026-12-25 10:00:00+00',0)"));
            Assert.Equal(2, await ExecAsync(c, t,
                "UPDATE subscription.\"SUB_CommissionAccruals\" SET \"StatementId\" = \"StatementId\""));
        }, system: true);
    }

    // ------------------------------------------------------------------
    // Harness: production classes over owner contexts
    // ------------------------------------------------------------------

    private SubscriptionDbContext SubContext()
        => Db!.CreateContext<SubscriptionDbContext>(Db.OwnerConnectionString, o => new SubscriptionDbContext(o));

    private OrdersDbContext OrdersContext(Guid? tenantId = null)
        => Db!.CreateContext<OrdersDbContext>(Db.OwnerConnectionString,
            o => new OrdersDbContext(o,
                tenantId is { } id ? new FixedTenant(id) : null));

    private CommissionAccrualProcessor Processor()
        => new(SubContext(), new FixedTime(FixedNow), _flags, new FactsPort(Db!));

    private CommissionBillingService Billing()
    {
        var http = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim("sub", SeedData.PlatformUser.ToString()) }, "test")),
            },
        };
        return new CommissionBillingService(SubContext(), http, new FixedTime(FixedNow),
            new AllowAllPermissions(), new AllowAllScope(), _flags, new FactsPort(Db!));
    }

    private OrderService OrderService()
    {
        var notifier = new HookNotifier(this);
        return new OrderService(OrdersContext(SeedData.TenantA), new FixedTenant(SeedData.TenantA),
            new HttpContextAccessor
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim("sub", SeedData.UserA.ToString()) }, "test")),
                },
            },
            new FixedTime(FixedNow),
            permissions: Proxy<IOrdersPermissionChecker>.Create(),
            tenantStatus: Proxy<IOrdersTenantStatusChecker>.Create(),
            stores: Proxy<IStoreResolver>.Create(),
            branches: Proxy<IBranchResolver>.Create(),
            availability: Proxy<IStoreAvailability>.Create(),
            publicLookup: Proxy<IStorePublicLookup>.Create(),
            validator: Proxy<ICatalogOrderValidator>.Create(),
            menuReader: Proxy<ICatalogPublishedMenuReader>.Create(),
            orderingSettings: Proxy<IBranchOrderingSettingsReader>.Create(),
            orderingTerms: Proxy<IStorePublishedOrderingTermsReader>.Create(),
            membership: Proxy<IOrdersStaffMembershipChecker>.Create(),
            tableContexts: Proxy<ITableContextResolver>.Create(),
            publicResolver: Proxy<ICatalogPublicOrderResolver>.Create(),
            completionNotifier: notifier);
    }

    /// <summary>Mirrors the Integration notifier bridge: post-commit
    /// hook into the accrual processor over real Orders facts.</summary>
    private sealed class HookNotifier(CommissionAccrualPgTests owner)
        : IOrderCompletionNotifier
    {
        public Task OnOrderCompletedAsync(Guid tenantId, Guid orderId,
            DateTime completedAtUtc, CancellationToken ct = default)
            => owner.Processor().ProcessOrderAsync(tenantId, orderId, completedAtUtc, ct);
    }

    /// <summary>Mirrors the Integration facts bridge mapping over
    /// the real Orders reader; a fresh Orders context per call so
    /// concurrent race legs never share a context.</summary>
    private sealed class FactsPort(ScratchDatabase db) : ICommissionOrderFactsPort
    {
        public async Task<CommissionOrderFacts?> GetAsync(
            Guid orderId, CancellationToken ct = default)
        {
            await using var orders = db.CreateContext<OrdersDbContext>(
                db.OwnerConnectionString, o => new OrdersDbContext(o));
            var facts = await new OrderCommissionFactsReader(orders)
                .GetCommissionFactsAsync(orderId, ct);
            return facts is null ? null : Map(facts);
        }

        public async Task<CommissionOrderFactsPage> ListCompletedAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
        {
            await using var orders = db.CreateContext<OrdersDbContext>(
                db.OwnerConnectionString, o => new OrdersDbContext(o));
            var page = await new OrderCommissionFactsReader(orders)
                .ListCompletedCommissionFactsAsync(
                    fromUtc, afterCompletedAtUtc, afterOrderId, take, ct);
            return new CommissionOrderFactsPage(page.Rows.Select(Map).ToList(),
                page.LastCompletedAtUtc, page.LastOrderId, page.HistoryCount);
        }


        public async Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
            DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
        {
            await using var orders = db.CreateContext<OrdersDbContext>(
                db.OwnerConnectionString, o => new OrdersDbContext(o));
            var page = await new OrderCommissionFactsReader(orders)
                .ListCompletedCommissionFactsForTenantAsync(
                    tenantId, fromUtc, toUtcExclusive,
                    afterCompletedAtUtc, afterOrderId, take, ct);
            return new CommissionOrderFactsPage(page.Rows.Select(Map).ToList(),
                page.LastCompletedAtUtc, page.LastOrderId, page.HistoryCount);
        }

        private static CommissionOrderFacts Map(OrderCommissionFactsDto f) => new(
            f.OrderId, f.TenantId, f.StoreId, f.BranchId, f.OrderNumber,
            f.Channel, f.OrderType, f.Total, f.Currency, f.CompletedAtUtc);
    }

    private sealed class Flags : IFeatureFlagEvaluator
    {
        public bool On { get; set; } = true;
        public Task<bool> IsEnabledAsync(string key, Guid tenantId,
            CancellationToken ct = default)
            => Task.FromResult(On && key == KnownFeatureFlags.SubscriptionCommission);
        public Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new EvaluatedFeatureFlagsDto(tenantId, "Development", 1,
                new Dictionary<string, bool>
                {
                    [KnownFeatureFlags.SubscriptionCommission] = On,
                }));
    }

    private sealed class AllowAllPermissions : ISubscriptionPermissionChecker
    {
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(true);
    }

    private sealed class AllowAllScope : ICommissionScopeDirectory
    {
        public Task<bool> TenantExistsAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> BranchBelongsToTenantAsync(
            Guid tenantId, Guid branchId, CancellationToken ct = default)
            => Task.FromResult(true);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FixedTenant(Guid tenantId) : ICurrentTenant
    {
        public bool IsResolved => true;
        public Guid? Id => tenantId;
        public Guid RequiredId => tenantId;
        public IDisposable Change(Guid? next) => new Noop();
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    /// <summary>Throwing port fake for OrderService legs the
    /// completion transition never calls; permission/active checks
    /// answer true. Any other call fails the test loudly instead
    /// of silently faking behaviour.</summary>
    private class Proxy<T> : DispatchProxy where T : class
    {
        public static T Create() => DispatchProxy.Create<T, Proxy<T>>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.ReturnType == typeof(Task<bool>))
                return Task.FromResult(true);
            // Detail projection enrichment (branch/store display
            // names) tolerates null; anything else the transition
            // leg needs must fail loudly rather than fake behaviour.
            if (targetMethod?.Name.StartsWith("Get", StringComparison.Ordinal) == true
                && targetMethod.ReturnType.IsGenericType
                && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var resultType = targetMethod.ReturnType.GetGenericArguments()[0];
                var fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))!
                    .MakeGenericMethod(resultType);
                return fromResult.Invoke(null, new object?[]
                {
                    resultType.IsValueType ? Activator.CreateInstance(resultType) : null,
                });
            }
            throw new NotSupportedException(
                $"Commission PG harness: {typeof(T).Name}.{targetMethod?.Name} "
                + "is not part of the completion-transition leg.");
        }
    }

    // ------------------------------------------------------------------
    // Seed / state helpers (owner raw SQL, SeedData precedent)
    // ------------------------------------------------------------------

    private async Task OwnerSqlAsync(string sql)
    {
        await using var connection = await Db!.OpenOwnerAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private Task SeedEnablementAsync(Guid? tenantId = null)
        => OwnerSqlAsync(
            "INSERT INTO subscription.\"SUB_CommissionEnablements\" "
            + "(\"Id\",\"TenantId\",\"Mode\",\"FromUtc\",\"Reason\",\"CreatedAtUtc\",\"FinalForceRequested\") "
            + $"VALUES (gen_random_uuid(),'{tenantId ?? SeedData.TenantA}','Live',"
            + "TIMESTAMPTZ '2026-12-20 00:00:00+00','pg test',"
            + "TIMESTAMPTZ '2026-12-20 00:00:00+00',false);");

    private Task SeedPlatformRateAsync()
        => OwnerSqlAsync(
            "INSERT INTO subscription.\"SUB_CommissionRates\" "
            + "(\"Id\",\"Scope\",\"RatePercent\",\"EffectiveFromUtc\",\"Reason\",\"CreatedAtUtc\") "
            + "VALUES (gen_random_uuid(),'Platform',3,"
            + "TIMESTAMPTZ '2026-12-01 00:00:00+00','pg test',"
            + "TIMESTAMPTZ '2026-12-01 00:00:00+00');");

    private async Task InsertOrderAsync(Guid orderId, Guid tenantId,
        DateTime? completedAt, string status = "Completed",
        string fulfillment = "HandedOver", decimal total = 1000m)
    {
        var sql = OrderSql(orderId, tenantId, status, fulfillment, total);
        if (completedAt is { } at) sql += HistorySql(orderId, at);
        await OwnerSqlAsync(sql);
    }

    private static string OrderSql(Guid orderId, Guid tenantId, string status,
        string fulfillment, decimal total = 1000m)
    {
        var store = tenantId == SeedData.TenantB ? SeedData.StoreB : SeedData.StoreA;
        var branch = tenantId == SeedData.TenantB ? SeedData.BranchB : SeedData.BranchA;
        var suffix = orderId.ToString("N")[..12];
        return "INSERT INTO orders.\"ORD_Orders\" (\"Id\",\"TenantId\",\"StoreId\",\"BranchId\","
            + "\"OrderNumber\",\"Channel\",\"OrderType\",\"OrderStatus\",\"PaymentStatus\","
            + "\"FulfillmentStatus\",\"CustomerName\",\"CustomerPhone\",\"Subtotal\","
            + "\"DeliveryCharge\",\"Total\",\"Currency\",\"AmountPaid\",\"IdempotencyKey\","
            + "\"IdempotencyFingerprint\",\"ConcurrencyStamp\",\"CreatedAtUtc\",\"UpdatedAtUtc\") "
            + $"VALUES ('{orderId}','{tenantId}','{store}','{branch}','DK-pg-{suffix}',"
            + $"'Staff','Takeaway','{status}','Paid','{fulfillment}','Customer','03001234567',"
            + $"{total.ToString(System.Globalization.CultureInfo.InvariantCulture)},0,"
            + $"{total.ToString(System.Globalization.CultureInfo.InvariantCulture)},"
            + $"'PKR',{total.ToString(System.Globalization.CultureInfo.InvariantCulture)},"
            + $"'pg-{suffix}','pg-fp-{suffix}','00000000-0000-0000-0000-0000000000aa',"
            + "TIMESTAMPTZ '2026-12-24 09:00:00+00',TIMESTAMPTZ '2026-12-24 09:00:00+00');";
    }

    private static string HistorySql(Guid orderId, DateTime completedAt)
        => "INSERT INTO orders.\"ORD_OrderStatusHistory\" "
            + "(\"Id\",\"OrderId\",\"Kind\",\"FromStatus\",\"ToStatus\",\"ActorUserId\","
            + "\"ActorKind\",\"CreatedAtUtc\") "
            + $"VALUES (gen_random_uuid(),'{orderId}','Status','Ready','Completed',"
            + $"'{SeedData.UserA}','Staff',"
            + $"TIMESTAMPTZ '{completedAt:yyyy-MM-dd HH:mm:ss}+00');";

    private static string AccrualSql(Guid orderId, Guid tenantId)
        => "INSERT INTO subscription.\"SUB_CommissionAccruals\" "
            + "(\"Id\",\"TenantId\",\"BranchId\",\"OrderId\",\"OrderNumber\",\"Channel\","
            + "\"OrderType\",\"OrderTotal\",\"Currency\",\"RatePercent\",\"RateSource\","
            + "\"CommissionAmount\",\"CompletedAtUtc\",\"AccruedAtUtc\",\"IsShadow\") "
            + $"VALUES (gen_random_uuid(),'{tenantId}','{SeedData.BranchA}','{orderId}',"
            + $"'DK-pg-{orderId.ToString("N")[..8]}','Staff','Takeaway',1000,'PKR',3,"
            + "'RecoveryOverride',30,TIMESTAMPTZ '2026-12-24 10:00:00+00',"
            + "TIMESTAMPTZ '2026-12-24 10:00:00+00',false);";

    private static string ExceptionSql(Guid orderId, Guid tenantId)
        => "INSERT INTO subscription.\"SUB_CommissionExceptions\" "
            + "(\"Id\",\"TenantId\",\"BranchId\",\"OrderId\",\"OrderNumber\",\"Channel\","
            + "\"OrderType\",\"OrderTotal\",\"Currency\",\"CompletedAtUtc\",\"IsShadow\","
            + "\"Reason\",\"Status\",\"FirstSeenAtUtc\",\"LastSeenAtUtc\",\"AttemptCount\") "
            + $"VALUES (gen_random_uuid(),'{tenantId}','{SeedData.BranchA}','{orderId}',"
            + $"'DK-pg-{orderId.ToString("N")[..8]}','Staff','Takeaway',1000,'PKR',"
            + "TIMESTAMPTZ '2026-12-24 10:00:00+00',false,'NoRateConfigured','Open',"
            + "TIMESTAMPTZ '2026-12-24 10:00:00+00',TIMESTAMPTZ '2026-12-24 10:00:00+00',1);";

    private async Task<Guid> InsertOpenExceptionAsync(
        Guid orderId, Guid tenantId, DateTime completedAt)
    {
        var id = Guid.NewGuid();
        await OwnerSqlAsync(
            "INSERT INTO subscription.\"SUB_CommissionExceptions\" "
            + "(\"Id\",\"TenantId\",\"BranchId\",\"StoreId\",\"OrderId\",\"OrderNumber\","
            + "\"Channel\",\"OrderType\",\"OrderTotal\",\"Currency\",\"CompletedAtUtc\","
            + "\"IsShadow\",\"Reason\",\"Status\",\"FirstSeenAtUtc\",\"LastSeenAtUtc\",\"AttemptCount\") "
            + $"VALUES ('{id}','{tenantId}','{SeedData.BranchA}','{SeedData.StoreA}','{orderId}',"
            + $"'DK-pg-{orderId.ToString("N")[..8]}','Staff','Takeaway',1000,'PKR',"
            + $"TIMESTAMPTZ '{completedAt:yyyy-MM-dd HH:mm:ss}+00',false,"
            + "'NoRateConfigured','Open',TIMESTAMPTZ '2026-12-24 10:00:00+00',"
            + "TIMESTAMPTZ '2026-12-24 10:00:00+00',1);");
        return id;
    }

    private async Task<(int Accruals, string? Status, string? Kind)> TerminalStateAsync(
        Guid orderId)
    {
        await using var sub = SubContext();
        var accruals = await sub.CommissionAccruals.IgnoreQueryFilters()
            .CountAsync(x => x.OrderId == orderId);
        var exception = await sub.CommissionExceptions.IgnoreQueryFilters()
            .Where(x => x.OrderId == orderId)
            .Select(x => new { x.Status, x.ResolutionKind }).SingleOrDefaultAsync();
        return (accruals, exception?.Status, exception?.ResolutionKind);
    }
}

/// <summary>
/// BILL-04 migration Down discipline (BILL-02 §12.2): pre-live
/// rollback only. With any financial row present the Down refuses
/// and leaves tables + rows intact; on an empty database it
/// succeeds and the Up re-applies cleanly. Own class = own
/// scratch database, so the destructive leg cannot touch the
/// race/RLS fixture.
/// </summary>
public sealed class CommissionMigrationDownPgTests : PgSecurityTestBase
{
    private const string PreviousMigration = "20261225065619_AddCommissionRatesAndPlanRate";

    private SubscriptionDbContext HistoryContext()
    {
        var options = new DbContextOptionsBuilder<SubscriptionDbContext>()
            .UseNpgsql(Db!.OwnerConnectionString, npgsql => npgsql.MigrationsHistoryTable(
                SubscriptionDbContext.MigrationsHistoryTable, SubscriptionDbContext.Schema))
            .Options;
        return new SubscriptionDbContext(options);
    }

    [Fact]
    public async Task Down_WithFinancialRows_RefusesAndLeavesTablesIntact()
    {
        RequireAvailable();
        await using (var connection = await Db!.OpenOwnerAsync())
        {
            await using var command = new NpgsqlCommand(
                "INSERT INTO subscription.\"SUB_CommissionEnablements\" "
                + "(\"Id\",\"TenantId\",\"Mode\",\"FromUtc\",\"Reason\",\"CreatedAtUtc\","
                + "\"FinalForceRequested\") VALUES (gen_random_uuid(),"
                + $"'{SeedData.TenantA}','Live',TIMESTAMPTZ '2026-12-20 00:00:00+00',"
                + "'pg test',TIMESTAMPTZ '2026-12-20 00:00:00+00',false)", connection);
            await command.ExecuteNonQueryAsync();
        }

        await using var context = HistoryContext();
        var migrator = context.Database.GetService<IMigrator>();
        var refusal = await Assert.ThrowsAnyAsync<Exception>(
            () => migrator.MigrateAsync(PreviousMigration));
        Assert.Contains("down refused", refusal.ToString(),
            StringComparison.OrdinalIgnoreCase);

        await using var check = await Db.OpenOwnerAsync();
        await using var count = new NpgsqlCommand(
            "SELECT count(*) FROM subscription.\"SUB_CommissionEnablements\"", check);
        Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Down_EmptyDatabase_Succeeds_UpReapplies()
    {
        RequireAvailable();
        await using var context = HistoryContext();
        var migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration);

        await using (var check = await Db!.OpenOwnerAsync())
        {
            await using var tables = new NpgsqlCommand(
                "SELECT count(*) FROM information_schema.tables "
                + "WHERE table_schema = 'subscription' AND table_name LIKE 'SUB_Commission%' "
                + "AND table_name <> 'SUB_CommissionRates'", check);
            Assert.Equal(0L, (long)(await tables.ExecuteScalarAsync())!);
        }

        await migrator.MigrateAsync();
        await using var verify = await Db.OpenOwnerAsync();
        await using var restored = new NpgsqlCommand(
            "SELECT count(*) FROM information_schema.tables "
            + "WHERE table_schema = 'subscription' AND table_name IN "
            + "('SUB_CommissionAccruals','SUB_CommissionExceptions',"
            + "'SUB_CommissionEnablements','SUB_CommissionSyncStates')", verify);
        Assert.Equal(4L, (long)(await restored.ExecuteScalarAsync())!);
    }
}
