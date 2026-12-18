using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Staff new-order notifications (D-119, F3 — PRD §14): the Orders mirror
/// of Subscription's TenantAlert inbox (SubscriptionAlertInboxTests shape).
/// A notification is staged inside the placement/cancel transaction, facts
/// frozen at creation; tenants list, count and mark-read only their own —
/// a foreign notification id is a plain not-found. Same harness shape as
/// OrdersMoneyCompositionTests.
/// COMPILE-VERIFIED ONLY — first executed verdict is CI.
/// </summary>
public sealed class OrdersNotificationTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();

    public OrdersNotificationTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker? permissions = null) => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        permissions ?? _permissions, _tenantStatus, _settings);

    private async Task<int> RowCountAsync()
        => await _db.OrderNotifications.IgnoreQueryFilters().CountAsync();

    [Fact]
    public async Task Placement_creates_exactly_one_NewOrder_notification_with_the_order_facts()
    {
        var s = Build();
        var placed = await OrdersSeed.CreatePendingAsync(s, "ntf-1");

        // The row committed WITH the placement (same transaction): reading
        // the set directly, past every service projection, sees exactly one.
        var row = Assert.Single(await _db.OrderNotifications.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(s.TenantId, row.TenantId);
        Assert.Equal(OrderNotificationKind.NewOrder, row.Kind);
        Assert.Equal(placed.Id, row.OrderId);
        Assert.Equal(placed.OrderNumber, row.OrderNumber);
        Assert.Equal(s.BranchId, row.BranchId);
        Assert.Equal(OrderChannel.Staff, row.Channel);
        Assert.Equal(placed.OrderType, row.OrderType);
        Assert.Equal(placed.Total, row.Total);
        Assert.Equal("PKR", row.Currency);
        Assert.Null(row.ReadAtUtc);

        var page = await s.Service.ListOrderNotificationsAsync(1, 20);
        var dto = Assert.Single(page.Items);
        Assert.Equal(row.Id, dto.Id);
        Assert.False(dto.IsRead);
        Assert.Equal(1, (await s.Service.GetUnreadNotificationCountAsync()).Value);
    }

    [Fact]
    public async Task An_idempotent_replay_does_not_duplicate_the_notification()
    {
        var s = Build();
        var request = OrdersSeed.StaffRequest(s, "ntf-replay");

        var first = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(first.IsSuccess, first.Failure?.Code);
        var replay = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(first.Value!.Id, replay.Value!.Id);

        // The replay returns before the insert path — no second row.
        Assert.Equal(1, await RowCountAsync());
    }

    [Fact]
    public async Task Public_placement_also_raises_a_NewOrder_notification()
    {
        var s = Build();
        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "ntf-pub-1"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var row = Assert.Single(await _db.OrderNotifications.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(OrderNotificationKind.NewOrder, row.Kind);
        Assert.Equal(OrderChannel.Website, row.Channel);
        Assert.Equal(s.TenantId, row.TenantId);
        Assert.Equal(placed.Value!.OrderNumber, row.OrderNumber);
    }

    [Fact]
    public async Task Cancel_raises_OrderCancelled_and_reject_raises_OrderRejected()
    {
        var s = Build();
        var cancelled = await OrdersSeed.CreatePendingAsync(s, "ntf-cancel");
        await OrdersSeed.TransitionAsync(s, cancelled, OrderStatus.Cancelled, "Customer cancelled");

        var rejected = await OrdersSeed.CreatePendingAsync(s, "ntf-reject");
        await OrdersSeed.TransitionAsync(s, rejected, OrderStatus.Rejected, "Kitchen closed");

        var rows = await _db.OrderNotifications.IgnoreQueryFilters().ToListAsync();
        // MVP-15: placement + terminal notification per order.
        Assert.Equal(4, rows.Count);
        var cancelRow = Assert.Single(rows, r => r.Kind == OrderNotificationKind.OrderCancelled);
        Assert.Equal(cancelled.Id, cancelRow.OrderId);
        Assert.Equal(cancelled.Total, cancelRow.Total);
        var rejectRow = Assert.Single(rows, r => r.Kind == OrderNotificationKind.OrderRejected);
        Assert.Equal(rejected.Id, rejectRow.OrderId);
        Assert.Equal(2, rows.Count(r => r.OrderId == rejected.Id));
    }

    [Fact]
    public async Task List_pages_newest_first_with_bounds_and_a_branch_filter()
    {
        var s = Build();
        var first = await OrdersSeed.CreatePendingAsync(s, "ntf-page-1");
        _time.Now = _time.Now.AddMinutes(1);
        var second = await OrdersSeed.CreatePendingAsync(s, "ntf-page-2");
        _time.Now = _time.Now.AddMinutes(1);
        var third = await OrdersSeed.CreatePendingAsync(s, "ntf-page-3");

        var page1 = await s.Service.ListOrderNotificationsAsync(1, 2);
        Assert.Equal(3, page1.TotalCount);
        Assert.Equal(2, page1.Items.Count);
        Assert.Equal(third.OrderNumber, page1.Items[0].OrderNumber);
        Assert.Equal(second.OrderNumber, page1.Items[1].OrderNumber);

        var page2 = await s.Service.ListOrderNotificationsAsync(2, 2);
        var last = Assert.Single(page2.Items);
        Assert.Equal(first.OrderNumber, last.OrderNumber);

        // Page size is clamped to the 1..100 bound, never honoured raw.
        var clamped = await s.Service.ListOrderNotificationsAsync(1, 500);
        Assert.Equal(100, clamped.PageSize);
        Assert.Equal(3, clamped.Items.Count);

        // The branch filter narrows to the branch's own notifications.
        var ownBranch = await s.Service.ListOrderNotificationsAsync(1, 20, s.BranchId);
        Assert.Equal(3, ownBranch.TotalCount);
        var otherBranch = await s.Service.ListOrderNotificationsAsync(1, 20, Guid.NewGuid());
        Assert.Equal(0, otherBranch.TotalCount);
        Assert.Empty(otherBranch.Items);
    }

    [Fact]
    public async Task Unread_count_and_mark_read_flow_with_idempotent_remark()
    {
        var s = Build();
        await OrdersSeed.CreatePendingAsync(s, "ntf-read-1");
        await OrdersSeed.CreatePendingAsync(s, "ntf-read-2");
        Assert.Equal(2, (await s.Service.GetUnreadNotificationCountAsync()).Value);

        var page = await s.Service.ListOrderNotificationsAsync(1, 20);
        var target = page.Items[0];
        var marked = await s.Service.MarkOrderNotificationReadAsync(target.Id);
        Assert.True(marked.IsSuccess, marked.Failure?.Code);
        Assert.True(marked.Value!.IsRead);
        Assert.Equal(_time.Now.UtcDateTime, marked.Value.ReadAtUtc);
        Assert.Equal(1, (await s.Service.GetUnreadNotificationCountAsync()).Value);

        // Re-marking an hour later changes nothing: the first read stands.
        _time.Now = _time.Now.AddHours(1);
        var again = await s.Service.MarkOrderNotificationReadAsync(target.Id);
        Assert.True(again.IsSuccess, again.Failure?.Code);
        Assert.Equal(marked.Value.ReadAtUtc, again.Value!.ReadAtUtc);
        Assert.Equal(1, (await s.Service.GetUnreadNotificationCountAsync()).Value);
    }

    [Fact]
    public async Task Another_tenants_notifications_are_invisible_and_unmarkable()
    {
        var s = Build();
        await OrdersSeed.CreatePendingAsync(s, "ntf-cross");
        var notification = Assert.Single((await s.Service.ListOrderNotificationsAsync(1, 20)).Items);

        // Under a different tenant context the inbox is empty, the unread
        // count is zero, and the foreign id is a plain not-found.
        _tenant.Id = Guid.NewGuid();
        var foreignPage = await s.Service.ListOrderNotificationsAsync(1, 20);
        Assert.Equal(0, foreignPage.TotalCount);
        Assert.Empty(foreignPage.Items);
        Assert.Equal(0, (await s.Service.GetUnreadNotificationCountAsync()).Value);
        var foreignMark = await s.Service.MarkOrderNotificationReadAsync(notification.Id);
        Assert.False(foreignMark.IsSuccess);
        Assert.Equal("orders.not_found", foreignMark.Failure!.Code);
        Assert.Equal(404, foreignMark.Failure.HttpStatus);

        // The owner's row is untouched by the foreign attempt.
        _tenant.Id = s.TenantId;
        var row = Assert.Single(await _db.OrderNotifications.IgnoreQueryFilters().ToListAsync());
        Assert.Null(row.ReadAtUtc);
        Assert.Equal(1, (await s.Service.GetUnreadNotificationCountAsync()).Value);
    }

    [Fact]
    public async Task Without_orders_view_the_inbox_is_empty_and_the_ops_are_forbidden()
    {
        var s = Build();
        await OrdersSeed.CreatePendingAsync(s, "ntf-guard");
        var notification = Assert.Single((await s.Service.ListOrderNotificationsAsync(1, 20)).Items);

        var denied = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup, _validator,
            _availability, _menuReader, new FakeOrdersPermissionChecker(allowAll: false), _tenantStatus, _settings);

        // The list answers the empty page on guard failure (ListOrdersAsync
        // pattern); the result-typed ops answer the standard 403.
        var page = await denied.ListOrderNotificationsAsync(1, 20);
        Assert.Equal(0, page.TotalCount);
        Assert.Empty(page.Items);
        var count = await denied.GetUnreadNotificationCountAsync();
        Assert.False(count.IsSuccess);
        Assert.Equal("orders.forbidden", count.Failure!.Code);
        Assert.Equal(403, count.Failure.HttpStatus);
        var mark = await denied.MarkOrderNotificationReadAsync(notification.Id);
        Assert.False(mark.IsSuccess);
        Assert.Equal("orders.forbidden", mark.Failure!.Code);
    }
}
