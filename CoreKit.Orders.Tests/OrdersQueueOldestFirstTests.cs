using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// ORD review P1: the work queue claimed "oldest first" but the list
/// read newest-first and the client re-sorted one 30-row page — past
/// 30 orders in a status the longest-waiting orders were not on the
/// page at all. OrderListQuery.OldestFirst makes the PAGE itself the
/// oldest orders (stable (CreatedAtUtc, Id) tiebreak); the default
/// stays newest-first for every other consumer. Permission, tenant
/// and authorized-branch scoping are unchanged by the sort. Also:
/// notification rows carry the order's CURRENT status so an old
/// unread alert cannot claim an answered order is still waiting.
/// </summary>
public sealed class OrdersQueueOldestFirstTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();

    public OrdersQueueOldestFirstTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker? permissions = null)
        => OrdersSeed.Build(_db, _tenant, _time, _actor,
            _stores, _lookup, _validator, _availability, _menuReader,
            permissions ?? new FakeOrdersPermissionChecker(allowAll: true),
            _tenantStatus);

    private Order Row(OrdersScenario s, int i, OrderStatus status, DateTime created,
        Guid? branchId = null, Guid? tenantId = null) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenantId ?? s.TenantId, StoreId = s.StoreId,
        BranchId = branchId ?? s.BranchId,
        OrderNumber = $"DK-Q-{i:D3}", Channel = OrderChannel.Website,
        OrderType = OrderType.Takeaway, OrderStatus = status,
        CustomerName = "Queue", CustomerPhone = "+923001234567",
        Subtotal = 100m, Total = 100m, Currency = "PKR",
        IdempotencyKey = $"queue-{i}-{status}-{branchId}-{tenantId}",
        IdempotencyFingerprint = new string('a', 64),
        CreatedAtUtc = created,
    };

    [Theory]
    [InlineData(OrderStatus.PendingConfirmation)]
    [InlineData(OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Preparing)]
    [InlineData(OrderStatus.Ready)]
    public async Task OldestFirst_FirstPageHoldsLongestWaiting_PastThirty(OrderStatus status)
    {
        var s = Build();
        var start = _time.Now.UtcDateTime.AddHours(-2);
        // 35 orders, one minute apart; inserted newest-first so row
        // order in the table cannot masquerade as the sort.
        var rows = Enumerable.Range(0, 35)
            .Select(i => Row(s, i, status, start.AddMinutes(i)))
            .Reverse().ToArray();
        _db.Orders.AddRange(rows);
        await _db.SaveChangesAsync();

        var page = await s.Service.ListOrdersAsync(new OrderListQuery(
            Status: status, Page: 1, PageSize: 30, OldestFirst: true));
        Assert.Equal(35, page.TotalCount);
        Assert.Equal(30, page.Items.Count);
        // The 30 OLDEST, in order — orders 30..34 (newest) are page 2.
        Assert.Equal(
            Enumerable.Range(0, 30).Select(i => $"DK-Q-{i:D3}"),
            page.Items.Select(x => x.OrderNumber));

        var page2 = await s.Service.ListOrdersAsync(new OrderListQuery(
            Status: status, Page: 2, PageSize: 30, OldestFirst: true));
        Assert.Equal(
            Enumerable.Range(30, 5).Select(i => $"DK-Q-{i:D3}"),
            page2.Items.Select(x => x.OrderNumber));

        // Default (no flag) is unchanged: newest first.
        var newest = await s.Service.ListOrdersAsync(new OrderListQuery(
            Status: status, Page: 1, PageSize: 30));
        Assert.Equal("DK-Q-034", newest.Items[0].OrderNumber);
        Assert.Equal("DK-Q-005", newest.Items[^1].OrderNumber);
    }

    [Fact]
    public async Task OldestFirst_SameTimestamp_StableIdTiebreakAcrossPages()
    {
        var s = Build();
        var at = _time.Now.UtcDateTime.AddHours(-1);
        var rows = Enumerable.Range(0, 35)
            .Select(i => Row(s, i, OrderStatus.PendingConfirmation, at)).ToArray();
        _db.Orders.AddRange(rows);
        await _db.SaveChangesAsync();

        var p1 = await s.Service.ListOrdersAsync(new OrderListQuery(
            Status: OrderStatus.PendingConfirmation, Page: 1, PageSize: 30, OldestFirst: true));
        var p2 = await s.Service.ListOrdersAsync(new OrderListQuery(
            Status: OrderStatus.PendingConfirmation, Page: 2, PageSize: 30, OldestFirst: true));
        var all = p1.Items.Concat(p2.Items).Select(x => x.Id).ToArray();
        Assert.Equal(35, all.Distinct().Count());
        Assert.Equal(rows.Select(r => r.Id).OrderBy(id => id), all);
    }

    [Fact]
    public async Task OldestFirst_KeepsPermissionTenantAndBranchScope()
    {
        var otherBranch = Guid.NewGuid();
        var s = Build();
        // Branch-only orders.view holder (D-153 pattern): only the
        // scenario branch is authorized.
        var branchOnly = OrdersSeed.Service(
            _db, _tenant, _time, _actor, _stores, _lookup, _validator,
            _availability, _menuReader, new FakeOrdersPermissionChecker(),
            _tenantStatus,
            branchGuard: new FakeBranchAccessGuard()
                .GrantBranch(OrdersPermissionNames.View, s.BranchId));
        var start = _time.Now.UtcDateTime.AddHours(-2);
        _db.Orders.AddRange(
            Row(s, 1, OrderStatus.PendingConfirmation, start.AddMinutes(5)),
            // Older, but another branch the caller cannot see.
            Row(s, 2, OrderStatus.PendingConfirmation, start, branchId: otherBranch),
            // Oldest, but another tenant.
            Row(s, 3, OrderStatus.PendingConfirmation, start.AddMinutes(-5),
                tenantId: Guid.NewGuid()));
        await _db.SaveChangesAsync();

        var page = await branchOnly.ListOrdersAsync(new OrderListQuery(
            Status: OrderStatus.PendingConfirmation, OldestFirst: true));
        var only = Assert.Single(page.Items);
        Assert.Equal("DK-Q-001", only.OrderNumber);

        // No orders.view: empty page, sort or not (fail closed).
        var denied = Build(new FakeOrdersPermissionChecker(allowAll: false));
        var empty = await denied.Service.ListOrdersAsync(new OrderListQuery(
            Status: OrderStatus.PendingConfirmation, OldestFirst: true));
        Assert.Empty(empty.Items);
        Assert.Equal(0, empty.TotalCount);
    }

    [Fact]
    public async Task Notification_CarriesCurrentOrderStatus_NotTheFrozenOne()
    {
        var s = Build();
        var order = await OrdersSeed.CreatePendingAsync(s, "queue-notif-1");
        // A colleague answers it; the alert stays unread for this user.
        await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed);

        var inbox = await s.Service.ListOrderNotificationsAsync(1, 50);
        var row = Assert.Single(inbox.Items, n => n.OrderId == order.Id);
        Assert.Equal(OrderStatus.Confirmed, row.OrderStatus);
        Assert.False(row.IsRead);
    }
}
