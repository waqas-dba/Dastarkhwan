using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Review fix (tenant-scope race): the tenant-scoped idempotency check
/// was check-then-insert with only an (OrderId, key) unique index, so
/// two concurrent recordings of one key against DIFFERENT orders of a
/// tenant both passed and both ledgered. The three money paths now run
/// check + insert inside a transaction holding an advisory lock on
/// hash(tenant + key). On PostgreSQL (ConnectionStrings__Default set)
/// this test fires the two recordings truly concurrently from two
/// contexts; on SQLite the lock call is skipped by design (SQLite
/// serializes writers), so the same assertions run sequentially —
/// exactly one recording, the reuse conflicts, nothing double-ledgered.
/// </summary>
public sealed class OrdersPaymentIdempotencyRaceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();

    public OrdersPaymentIdempotencyRaceTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker permissions) => OrdersSeed.Build(_db, _tenant, _time, _actor,
        _stores, _lookup, _validator, _availability, _menuReader, permissions, _tenantStatus);

    private static RecordOrderPaymentRequest Payment(decimal amount, string key)
        => new(Amount: amount, Method: OrderPaymentMethod.Cash, IdempotencyKey: key);

    [Fact]
    public async Task Same_key_on_two_orders_records_exactly_once()
    {
        var permissions = new FakeOrdersPermissionChecker(allowAll: true);
        var s = Build(permissions);
        var first = await OrdersSeed.CreateConfirmedAsync(s, "race-1");
        var second = await OrdersSeed.CreateConfirmedAsync(s, "race-2");

        OrdersResult<OrderDetailDto> a, b;
        if (_testDb.IsPostgres)
        {
            // Two contexts = two connections = a real race for the
            // advisory lock; the loser must see the winner's row.
            await using var db2 = new OrdersDbContext(
                _testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
            var service2 = OrdersSeed.Service(db2, _tenant, _time, _actor,
                _stores, _lookup, _validator, _availability, _menuReader,
                permissions, _tenantStatus);
            var gate = new TaskCompletionSource();
            async Task<OrdersResult<OrderDetailDto>> Fire(Func<Task<OrdersResult<OrderDetailDto>>> call)
            {
                await gate.Task;
                return await call();
            }
            var t1 = Task.Run(() => Fire(() =>
                s.Service.RecordPaymentAsync(first.Id, Payment(first.Total, "race-key"))));
            var t2 = Task.Run(() => Fire(() =>
                service2.RecordPaymentAsync(second.Id, Payment(second.Total, "race-key"))));
            gate.SetResult();
            a = await t1;
            b = await t2;
        }
        else
        {
            a = await s.Service.RecordPaymentAsync(first.Id, Payment(first.Total, "race-key"));
            b = await s.Service.RecordPaymentAsync(second.Id, Payment(second.Total, "race-key"));
        }

        var results = new[] { a, b };
        Assert.Single(results, r => r.IsSuccess);
        var loser = Assert.Single(results, r => !r.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", loser.Failure!.Code);

        _db.ChangeTracker.Clear();
        var rows = await _db.OrderPayments.AsNoTracking()
            .Where(x => x.IdempotencyKey == "race-key").ToListAsync();
        Assert.Single(rows);
        var orders = await _db.Orders.AsNoTracking()
            .Where(x => x.Id == first.Id || x.Id == second.Id).ToListAsync();
        Assert.Single(orders, o => o.PaymentStatus == PaymentStatus.Paid);
        Assert.Single(orders, o => o.AmountPaid == 0m);
    }

    [Fact]
    public async Task Refund_key_reused_on_another_order_conflicts_and_records_nothing()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var first = await OrdersSeed.CreateConfirmedAsync(s, "race-r1");
        var second = await OrdersSeed.CreateConfirmedAsync(s, "race-r2");
        foreach (var (order, key) in new[] { (first, "race-r1-pay"), (second, "race-r2-pay") })
            Assert.True((await s.Service.RecordPaymentAsync(order.Id, Payment(order.Total, key))).IsSuccess);

        var refund = new RefundOrderPaymentRequest(
            Amount: first.Total, Method: OrderPaymentMethod.Cash, IdempotencyKey: "race-refund-key");
        Assert.True((await s.Service.RefundPaymentAsync(first.Id, refund)).IsSuccess);
        // Identical replay on the same order still succeeds.
        Assert.True((await s.Service.RefundPaymentAsync(first.Id, refund)).IsSuccess);
        var reuse = await s.Service.RefundPaymentAsync(second.Id,
            refund with { Amount = second.Total });
        Assert.False(reuse.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", reuse.Failure!.Code);

        _db.ChangeTracker.Clear();
        var rows = await _db.OrderPayments.AsNoTracking()
            .Where(x => x.IdempotencyKey == "race-refund-key").ToListAsync();
        Assert.Single(rows);
    }
}
