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
/// BILL-05 PostgreSQL proofs for commission adjustments that
/// SQLite cannot arbitrate: duplicate refund hook vs sweep race
/// (exactly one reversal per refund payment row), concurrent
/// partial refunds under the per-order advisory lock (cumulative
/// cap exact, never exceeded), the real OrderService refund hook
/// firing for a non-Delivery order type with idempotent replay,
/// manual-adjustment idempotency race, RLS legs for
/// SUB_CommissionAdjustments, and sweep idempotence. Env-gated
/// exactly like the rest of this suite; contexts connect as the
/// owner (system-scope equivalent), RLS legs run as
/// dastarkhwan_app. The port adapter below mirrors the
/// Integration bridges' mapping (that project is not referenced
/// by this suite); reader, processor, adjustment service and
/// OrderService are the production classes over real tables.
/// </summary>
public sealed class CommissionAdjustmentPgTests : PgSecurityTestBase
{
    private static readonly DateTime CompletedAt = new(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTimeOffset FixedNow =
        new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
    private readonly Flags _flags = new();

    [Fact]
    public async Task DuplicateRefundHookVsSweepRace_ExactlyOneReversal_NeverThrows()
    {
        RequireAvailable();
        await SeedEnablementAsync();
        await SeedPlatformRateAsync(3m);
        for (var round = 0; round < 5; round++)
        {
            var orderId = Guid.NewGuid();
            await InsertOrderAsync(orderId, CompletedAt.AddMinutes(round), total: 1000m);
            var accrued = await Processor().ProcessOrderAsync(
                SeedData.TenantA, orderId, CompletedAt.AddMinutes(round));
            Assert.Equal("Accrued", accrued.Outcome);
            var paymentId = await InsertRefundAsync(orderId, 1000m,
                CompletedAt.AddHours(1).AddMinutes(round));

            using var gate = new ManualResetEventSlim(false);
            var hook1 = Task.Run(async () =>
            {
                gate.Wait();
                return await Processor().ProcessRefundsAsync(
                    SeedData.TenantA, orderId, paymentId);
            });
            var hook2 = Task.Run(async () =>
            {
                gate.Wait();
                return await Processor().ProcessRefundsAsync(
                    SeedData.TenantA, orderId, paymentId);
            });
            var sweep = Task.Run(async () =>
            {
                gate.Wait();
                return await Processor().SweepAsync();
            });
            gate.Set();
            var results = new[]
            {
                Assert.Single(await hook1), Assert.Single(await hook2),
            };
            var sweepResult = await sweep;
            Assert.Equal(0, sweepResult.Errors);
            Assert.All(results, r => Assert.True(
                r.Outcome is "ReversalRecorded" or "AlreadyRecorded", r.Outcome));

            await using var sub = SubContext();
            var rows = await sub.CommissionAdjustments.IgnoreQueryFilters()
                .Where(x => x.OrderPaymentId == paymentId).ToListAsync();
            var row = Assert.Single(rows);
            Assert.Equal(30m, row.Amount);
            Assert.Equal("RefundReversal", row.Kind);
        }
        // Sweep idempotence after the races: no new work.
        var again = await Processor().SweepAsync();
        Assert.Equal(0, again.RefundsRecorded);
        Assert.Equal(0, again.NewWork);
    }

    [Fact]
    public async Task ConcurrentPartialRefunds_CumulativeCapExact_NeverExceeded()
    {
        RequireAvailable();
        await SeedEnablementAsync();
        await SeedPlatformRateAsync(2.5m); // T=999 → C=24.98
        var orderId = Guid.NewGuid();
        await InsertOrderAsync(orderId, CompletedAt, total: 999m);
        var accrued = await Processor().ProcessOrderAsync(
            SeedData.TenantA, orderId, CompletedAt);
        Assert.Equal("Accrued", accrued.Outcome);
        var payments = new List<Guid>();
        for (var i = 0; i < 3; i++)
            payments.Add(await InsertRefundAsync(orderId, 333m, CompletedAt.AddHours(1 + i)));

        using var gate = new ManualResetEventSlim(false);
        var tasks = payments.Select(paymentId => Task.Run(async () =>
        {
            gate.Wait();
            return Assert.Single(await Processor().ProcessRefundsAsync(
                SeedData.TenantA, orderId, paymentId));
        })).ToList();
        gate.Set();
        var results = await Task.WhenAll(tasks);
        // A hook naming one refund row drives EVERY refund row for
        // the order (BILL-06 full drive; the caller-visible result
        // is the named row's), so under concurrency the first drive
        // can record all three reversals and the other callers
        // truthfully see their named row AlreadyRecorded. Asserting
        // every caller ReversalRecorded predated the full drive
        // and flaked CI (test-postgres-security). Exactly-once is
        // proven by the row assertions below; here: every caller
        // decided cleanly, at least one recorded (the drive that
        // posts the first row posts its named row first), and the
        // three results name three distinct adjustment rows.
        Assert.All(results, r => Assert.True(
            r.Outcome is "ReversalRecorded" or "AlreadyRecorded", r.Outcome));
        Assert.Contains(results, r => r.Outcome == "ReversalRecorded");
        Assert.Equal(3, results.Select(r => r.AdjustmentId).Distinct().Count());
        Assert.All(results, r => Assert.NotNull(r.AdjustmentId));

        await using var sub = SubContext();
        var rows = await sub.CommissionAdjustments.IgnoreQueryFilters()
            .Where(x => x.OrderId == orderId).ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.Equal(24.98m, rows.Sum(x => x.Amount));
        Assert.All(rows, row =>
        {
            Assert.True(row.Amount >= 0m);
            Assert.True(row.CumulativeReversedAfter <= 24.98m);
        });
        Assert.Equal(24.98m, rows.Max(x => x.CumulativeReversedAfter));
    }

    [Fact]
    public async Task RefundHook_TakeawayOrder_RealOrderService_ReplayExactlyOnce()
    {
        RequireAvailable();
        await SeedEnablementAsync();
        await SeedPlatformRateAsync(3m);
        var orderId = Guid.NewGuid();
        // Takeaway (not Delivery): the COD reopen hook stays
        // Delivery-only, the commission reversal must still fire.
        await InsertOrderAsync(orderId, CompletedAt, total: 1000m);
        var accrued = await Processor().ProcessOrderAsync(
            SeedData.TenantA, orderId, CompletedAt);
        Assert.Equal("Accrued", accrued.Outcome);

        var request = new RefundOrderPaymentRequest(
            Amount: 400m, Method: OrderPaymentMethod.Cash,
            IdempotencyKey: "bill05-refund-hook");
        var refunded = await OrderService().RefundPaymentAsync(orderId, request);
        Assert.True(refunded.IsSuccess, refunded.Failure?.Message);

        await using (var sub = SubContext())
        {
            var row = Assert.Single(await sub.CommissionAdjustments.IgnoreQueryFilters()
                .Where(x => x.OrderId == orderId).ToListAsync());
            Assert.Equal(12m, row.Amount); // 3% of 400 cumulative
            Assert.NotNull(row.OrderPaymentId);
        }

        // Idempotent replay re-offers the hook; exactly-once holds.
        var replay = await OrderService().RefundPaymentAsync(orderId, request);
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        await using (var sub = SubContext())
        {
            Assert.Single(await sub.CommissionAdjustments.IgnoreQueryFilters()
                .Where(x => x.OrderId == orderId).ToListAsync());
        }
    }

    [Fact]
    public async Task ManualAdjustment_SameKeyRace_OneRowBothReplay()
    {
        RequireAvailable();
        await SeedEnablementAsync();
        var request = new CreateCommissionAdjustmentRequest(
            "ManualCredit", 10m, "race correction", "bill05-manual-race");
        using var gate = new ManualResetEventSlim(false);
        var first = Task.Run(async () =>
        {
            gate.Wait();
            return await Adjustments().CreateManualAdjustmentAsync(SeedData.TenantA, request);
        });
        var second = Task.Run(async () =>
        {
            gate.Wait();
            return await Adjustments().CreateManualAdjustmentAsync(SeedData.TenantA, request);
        });
        gate.Set();
        var results = await Task.WhenAll(first, second);
        Assert.All(results, r => Assert.True(r.IsSuccess, r.Failure?.Message));
        Assert.Equal(results[0].Value!.Id, results[1].Value!.Id);
        await using var sub = SubContext();
        Assert.Single(await sub.CommissionAdjustments.IgnoreQueryFilters()
            .Where(x => x.IdempotencyKey == "bill05-manual-race").ToListAsync());
        Assert.Single(await sub.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "commission.adjustment_created").ToListAsync());
    }

    [Fact]
    public async Task AdjustmentsTable_RlsLegs_TenantPlatformSystem()
    {
        RequireAvailable();
        await SeedEnablementAsync();
        await SeedEnablementAsync(SeedData.TenantB);
        var orderA = Guid.NewGuid();
        var orderB = Guid.NewGuid();
        await OwnerSqlAsync(
            AccrualSql(orderA, SeedData.TenantA) + AccrualSql(orderB, SeedData.TenantB));
        // Adjustment rows reference the seeded accruals by order.
        await OwnerSqlAsync(
            AdjustmentSql(orderA, SeedData.TenantA) + AdjustmentSql(orderB, SeedData.TenantB));

        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(1, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionAdjustments\""));
            Assert.Equal(0, await CountAsync(c, t,
                $"SELECT count(*) FROM subscription.\"SUB_CommissionAdjustments\" WHERE \"TenantId\" = '{SeedData.TenantB}'"));
            Assert.Equal(0, await ExecAsync(c, t,
                "UPDATE subscription.\"SUB_CommissionAdjustments\" SET \"Amount\" = 999"));
            Assert.Equal(0, await ExecAsync(c, t,
                "DELETE FROM subscription.\"SUB_CommissionAdjustments\""));
        }, tenant: SeedData.TenantA);

        var insertRefused = await Assert.ThrowsAsync<PostgresException>(() =>
            AsAppAsync(async (c, t) =>
            {
                await ExecAsync(c, t, AdjustmentSql(orderA, SeedData.TenantA));
            }, tenant: SeedData.TenantA));
        Assert.Equal("42501", insertRefused.SqlState);

        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(0, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionAdjustments\""));
        });

        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(2, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionAdjustments\""));
        }, platform: true);

        await AsAppAsync(async (c, t) =>
        {
            Assert.Equal(2, await CountAsync(c, t,
                "SELECT count(*) FROM subscription.\"SUB_CommissionAdjustments\""));
            Assert.Equal(2, await ExecAsync(c, t,
                "UPDATE subscription.\"SUB_CommissionAdjustments\" SET \"StatementId\" = \"StatementId\""));
        }, system: true);
    }

    // ------------------------------------------------------------------
    // Harness
    // ------------------------------------------------------------------

    private SubscriptionDbContext SubContext()
        => Db!.CreateContext<SubscriptionDbContext>(Db.OwnerConnectionString, o => new SubscriptionDbContext(o));

    private OrdersDbContext OrdersContext(Guid? tenantId = null)
        => Db!.CreateContext<OrdersDbContext>(Db.OwnerConnectionString,
            o => new OrdersDbContext(o,
                tenantId is { } id ? new FixedTenant(id) : null));

    private CommissionAccrualProcessor Processor()
    {
        var port = new FactsPort(Db!);
        return new CommissionAccrualProcessor(
            SubContext(), new FixedTime(FixedNow), _flags, port, refundFacts: port);
    }

    private CommissionAdjustmentService Adjustments()
    {
        var http = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim("sub", SeedData.PlatformUser.ToString()) }, "test")),
            },
        };
        return new CommissionAdjustmentService(SubContext(), http, new FixedTime(FixedNow),
            new AllowAllPermissions(), new AllowAllScope());
    }

    private OrderService OrderService()
        => new(OrdersContext(SeedData.TenantA), new FixedTenant(SeedData.TenantA),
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
            completionNotifier: new HookNotifier(this),
            refundNotifier: new RefundHookNotifier(this));

    private sealed class HookNotifier(CommissionAdjustmentPgTests owner)
        : IOrderCompletionNotifier
    {
        public Task OnOrderCompletedAsync(Guid tenantId, Guid orderId,
            DateTime completedAtUtc, CancellationToken ct = default)
            => owner.Processor().ProcessOrderAsync(tenantId, orderId, completedAtUtc, ct);
    }

    /// <summary>Mirrors the Integration refund-notifier bridge.</summary>
    private sealed class RefundHookNotifier(CommissionAdjustmentPgTests owner)
        : IOrderRefundNotifier
    {
        public Task OnOrderRefundedAsync(Guid tenantId, Guid orderId,
            Guid orderPaymentId, CancellationToken ct = default)
            => owner.Processor().ProcessRefundsAsync(tenantId, orderId, orderPaymentId, ct);
    }

    /// <summary>Mirrors the Integration facts/refund bridge mapping
    /// over the real Orders reader; a fresh Orders context per call
    /// so concurrent race legs never share a context.</summary>
    private sealed class FactsPort(ScratchDatabase db)
        : ICommissionOrderFactsPort, ICommissionRefundFactsPort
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

        public async Task<IReadOnlyList<CommissionRefundFacts>> GetForOrderAsync(
            Guid orderId, CancellationToken ct = default)
        {
            await using var orders = db.CreateContext<OrdersDbContext>(
                db.OwnerConnectionString, o => new OrdersDbContext(o));
            var rows = await new OrderCommissionFactsReader(orders)
                .GetCommissionRefundsForOrderAsync(orderId, ct);
            return rows.Select(MapRefund).ToList();
        }

        public async Task<CommissionRefundFactsPage> ListRefundsAsync(
            DateTime fromUtc, DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
            int take, CancellationToken ct = default)
        {
            await using var orders = db.CreateContext<OrdersDbContext>(
                db.OwnerConnectionString, o => new OrdersDbContext(o));
            var page = await new OrderCommissionFactsReader(orders)
                .ListCommissionRefundsAsync(
                    fromUtc, afterRefundedAtUtc, afterOrderPaymentId, take, ct);
            return new CommissionRefundFactsPage(page.Rows.Select(MapRefund).ToList(),
                page.LastRefundedAtUtc, page.LastOrderPaymentId, page.RowCount);
        }


        public async Task<CommissionRefundFactsPage> ListRefundsForTenantAsync(
            Guid tenantId, DateTime fromUtc,
            DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
            int take, CancellationToken ct = default)
        {
            await using var orders = db.CreateContext<OrdersDbContext>(
                db.OwnerConnectionString, o => new OrdersDbContext(o));
            var page = await new OrderCommissionFactsReader(orders)
                .ListCommissionRefundsForTenantAsync(
                    tenantId, fromUtc, afterRefundedAtUtc, afterOrderPaymentId,
                    take, ct);
            return new CommissionRefundFactsPage(page.Rows.Select(MapRefund).ToList(),
                page.LastRefundedAtUtc, page.LastOrderPaymentId, page.RowCount);
        }

        private static CommissionOrderFacts Map(OrderCommissionFactsDto f) => new(
            f.OrderId, f.TenantId, f.StoreId, f.BranchId, f.OrderNumber,
            f.Channel, f.OrderType, f.Total, f.Currency, f.CompletedAtUtc);

        private static CommissionRefundFacts MapRefund(OrderCommissionRefundDto f) => new(
            f.OrderPaymentId, f.OrderId, f.TenantId, f.BranchId, f.RefundedAmount,
            f.CumulativeRefunded, f.RefundedAtUtc, f.OrderTotal, f.Currency,
            f.CompletedAtUtc);
    }

    private sealed class Flags : IFeatureFlagEvaluator
    {
        public Task<bool> IsEnabledAsync(string key, Guid tenantId,
            CancellationToken ct = default)
            => Task.FromResult(key == KnownFeatureFlags.SubscriptionCommission);
        public Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(new EvaluatedFeatureFlagsDto(tenantId, "Development", 1,
                new Dictionary<string, bool>
                {
                    [KnownFeatureFlags.SubscriptionCommission] = true,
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

    private class Proxy<T> : DispatchProxy where T : class
    {
        public static T Create() => DispatchProxy.Create<T, Proxy<T>>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.ReturnType == typeof(Task<bool>))
                return Task.FromResult(true);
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
                $"Commission adjustment PG harness: {typeof(T).Name}.{targetMethod?.Name} " +
                "is not part of the refund leg.");
        }
    }

    // ------------------------------------------------------------------
    // Seed helpers (owner raw SQL, BILL-04 precedent)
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

    private Task SeedPlatformRateAsync(decimal rate)
        => OwnerSqlAsync(
            "INSERT INTO subscription.\"SUB_CommissionRates\" "
            + "(\"Id\",\"Scope\",\"RatePercent\",\"EffectiveFromUtc\",\"Reason\",\"CreatedAtUtc\") "
            + $"VALUES (gen_random_uuid(),'Platform',{rate.ToString(System.Globalization.CultureInfo.InvariantCulture)},"
            + "TIMESTAMPTZ '2026-12-01 00:00:00+00','pg test',"
            + "TIMESTAMPTZ '2026-12-01 00:00:00+00');");

    private async Task InsertOrderAsync(Guid orderId, DateTime completedAt, decimal total)
    {
        var suffix = orderId.ToString("N")[..12];
        var amount = total.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await OwnerSqlAsync(
            "INSERT INTO orders.\"ORD_Orders\" (\"Id\",\"TenantId\",\"StoreId\",\"BranchId\","
            + "\"OrderNumber\",\"Channel\",\"OrderType\",\"OrderStatus\",\"PaymentStatus\","
            + "\"FulfillmentStatus\",\"CustomerName\",\"CustomerPhone\",\"Subtotal\","
            + "\"DeliveryCharge\",\"Total\",\"Currency\",\"AmountPaid\",\"AmountRefunded\","
            + "\"IdempotencyKey\",\"IdempotencyFingerprint\",\"ConcurrencyStamp\","
            + "\"CreatedAtUtc\",\"UpdatedAtUtc\") "
            + $"VALUES ('{orderId}','{SeedData.TenantA}','{SeedData.StoreA}','{SeedData.BranchA}',"
            + $"'DK-pg-{suffix}','Staff','Takeaway','Completed','Paid','HandedOver',"
            + $"'Customer','03001234567',{amount},0,{amount},'PKR',{amount},0,"
            + $"'pg-{suffix}','pg-fp-{suffix}','00000000-0000-0000-0000-0000000000aa',"
            + "TIMESTAMPTZ '2026-12-24 09:00:00+00',TIMESTAMPTZ '2026-12-24 09:00:00+00');"
            + "INSERT INTO orders.\"ORD_OrderStatusHistory\" "
            + "(\"Id\",\"OrderId\",\"Kind\",\"FromStatus\",\"ToStatus\",\"ActorUserId\","
            + "\"ActorKind\",\"CreatedAtUtc\") "
            + $"VALUES (gen_random_uuid(),'{orderId}','Status','Ready','Completed',"
            + $"'{SeedData.UserA}','Staff',"
            + $"TIMESTAMPTZ '{completedAt:yyyy-MM-dd HH:mm:ss}+00');");
    }

    private async Task<Guid> InsertRefundAsync(Guid orderId, decimal amount, DateTime atUtc)
    {
        var paymentId = Guid.NewGuid();
        var value = amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await OwnerSqlAsync(
            "INSERT INTO orders.\"ORD_OrderPayments\" "
            + "(\"Id\",\"OrderId\",\"Method\",\"Amount\",\"Status\",\"RecordedByUserId\","
            + "\"IdempotencyKey\",\"IdempotencyFingerprint\",\"CreatedAtUtc\") "
            + $"VALUES ('{paymentId}','{orderId}','Cash',{value},'Refunded',"
            + $"'{SeedData.UserA}','pg-refund-{paymentId:N}','pg-refund-fp-{paymentId:N}',"
            + $"TIMESTAMPTZ '{atUtc:yyyy-MM-dd HH:mm:ss}+00');"
            + $"UPDATE orders.\"ORD_Orders\" SET \"AmountRefunded\" = \"AmountRefunded\" + {value} "
            + $"WHERE \"Id\" = '{orderId}';");
        return paymentId;
    }

    private static string AccrualSql(Guid orderId, Guid tenantId)
        => "INSERT INTO subscription.\"SUB_CommissionAccruals\" "
            + "(\"Id\",\"TenantId\",\"BranchId\",\"OrderId\",\"OrderNumber\",\"Channel\","
            + "\"OrderType\",\"OrderTotal\",\"Currency\",\"RatePercent\",\"RateSource\","
            + "\"CommissionAmount\",\"CompletedAtUtc\",\"AccruedAtUtc\",\"IsShadow\") "
            + $"VALUES (gen_random_uuid(),'{tenantId}','{SeedData.BranchA}','{orderId}',"
            + $"'DK-pg-{orderId.ToString("N")[..8]}','Staff','Takeaway',1000,'PKR',3,"
            + "'RecoveryOverride',30,TIMESTAMPTZ '2026-12-24 10:00:00+00',"
            + "TIMESTAMPTZ '2026-12-24 10:00:00+00',false);";

    private static string AdjustmentSql(Guid orderId, Guid tenantId)
        => "INSERT INTO subscription.\"SUB_CommissionAdjustments\" "
            + "(\"Id\",\"TenantId\",\"BranchId\",\"AccrualId\",\"OrderId\",\"Kind\","
            + "\"OrderPaymentId\",\"RefundedAmount\",\"CumulativeRefundedAfter\","
            + "\"CumulativeReversedAfter\",\"Amount\",\"Currency\",\"IsShadow\",\"CreatedAtUtc\") "
            + $"SELECT gen_random_uuid(),'{tenantId}','{SeedData.BranchA}',\"Id\",'{orderId}',"
            + "'RefundReversal',gen_random_uuid(),1000,1000,30,30,'PKR',false,"
            + "TIMESTAMPTZ '2026-12-24 11:00:00+00' "
            + $"FROM subscription.\"SUB_CommissionAccruals\" WHERE \"OrderId\" = '{orderId}';";
}

/// <summary>
/// BILL-05 migration Down discipline (BILL-02 §12.2): pre-live
/// rollback only. With an adjustment row present the Down refuses
/// and leaves the table intact; on an empty database it succeeds
/// and the Up re-applies cleanly. Own class = own scratch
/// database, so the destructive leg cannot touch other fixtures.
/// </summary>
public sealed class CommissionAdjustmentsMigrationDownPgTests : PgSecurityTestBase
{
    private const string PreviousMigration =
        "20261225085106_AddCommissionAccrualsExceptionsEnablements";

    private SubscriptionDbContext HistoryContext()
    {
        var options = new DbContextOptionsBuilder<SubscriptionDbContext>()
            .UseNpgsql(Db!.OwnerConnectionString, npgsql => npgsql.MigrationsHistoryTable(
                SubscriptionDbContext.MigrationsHistoryTable, SubscriptionDbContext.Schema))
            .Options;
        return new SubscriptionDbContext(options);
    }

    [Fact]
    public async Task Down_WithAdjustmentRow_RefusesAndLeavesTableIntact()
    {
        RequireAvailable();
        await using (var connection = await Db!.OpenOwnerAsync())
        {
            await using var command = new NpgsqlCommand(
                "INSERT INTO subscription.\"SUB_CommissionAdjustments\" "
                + "(\"Id\",\"TenantId\",\"Kind\",\"IdempotencyKey\",\"Amount\",\"Currency\","
                + "\"IsShadow\",\"Reason\",\"CreatedAtUtc\") VALUES (gen_random_uuid(),"
                + $"'{SeedData.TenantA}','ManualCredit','down-test',10,'PKR',false,"
                + "'pg test',TIMESTAMPTZ '2026-12-24 10:00:00+00')", connection);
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
            "SELECT count(*) FROM subscription.\"SUB_CommissionAdjustments\"", check);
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
                + "WHERE table_schema = 'subscription' "
                + "AND table_name = 'SUB_CommissionAdjustments'", check);
            Assert.Equal(0L, (long)(await tables.ExecuteScalarAsync())!);
        }

        await migrator.MigrateAsync();
        await using var verify = await Db.OpenOwnerAsync();
        await using var restored = new NpgsqlCommand(
            "SELECT count(*) FROM information_schema.tables "
            + "WHERE table_schema = 'subscription' "
            + "AND table_name = 'SUB_CommissionAdjustments'", verify);
        Assert.Equal(1L, (long)(await restored.ExecuteScalarAsync())!);
        await using var policies = new NpgsqlCommand(
            "SELECT count(*) FROM pg_policies WHERE schemaname = 'subscription' "
            + "AND tablename = 'SUB_CommissionAdjustments'", verify);
        Assert.Equal(4L, (long)(await policies.ExecuteScalarAsync())!);
    }
}
