using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Per-user notification read state (D-124, B-06): since B-06 a read is an
/// ORD_OrderNotificationReads row keyed by (NotificationId, UserId), so
/// the unread count, the list's IsRead/ReadAtUtc and mark-read are all
/// computed for the CALLING user — one staff member marking a notification
/// read no longer clears the badge for everyone (the D-119 shared
/// ReadAtUtc break). Two services over one DbContext, differing only in
/// their actor, model the two staff members. Same harness shape as
/// OrdersNotificationTests.
/// </summary>
public sealed class OrdersNotificationPerUserTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actorOne = Guid.NewGuid();
    private readonly Guid _actorTwo = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();

    public OrdersNotificationPerUserTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrderService ServiceFor(Guid actor) => OrdersSeed.Service(
        _db, _tenant, _time, actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings);

    /// <summary>Builds the scenario once (through user one's service) and
    /// returns user two's service over the same tenant and data.</summary>
    private (OrdersScenario Scenario, OrderService Other) Build()
    {
        var scenario = OrdersSeed.Build(
            _db, _tenant, _time, _actorOne, _stores, _lookup, _validator, _availability, _menuReader,
            _permissions, _tenantStatus, _settings);
        return (scenario, ServiceFor(_actorTwo));
    }

    private async Task<int> ReadRowCountAsync()
        => await _db.OrderNotificationReads.CountAsync();

    [Fact]
    public async Task Two_users_have_independent_unread_badges()
    {
        var (s, other) = Build();
        await OrdersSeed.CreatePendingAsync(s, "pu-1");
        await OrdersSeed.CreatePendingAsync(s, "pu-2");

        // Both staff members start with the same two unread.
        Assert.Equal(2, (await s.Service.GetUnreadNotificationCountAsync()).Value);
        Assert.Equal(2, (await other.GetUnreadNotificationCountAsync()).Value);

        // User one reads one notification...
        var pageOne = await s.Service.ListOrderNotificationsAsync(1, 20);
        var target = pageOne.Items[0];
        var marked = await s.Service.MarkOrderNotificationReadAsync(target.Id);
        Assert.True(marked.IsSuccess, marked.Failure?.Code);
        Assert.True(marked.Value!.IsRead);

        // ...user one's badge drops, user two's does not (the B-06 break).
        Assert.Equal(1, (await s.Service.GetUnreadNotificationCountAsync()).Value);
        Assert.Equal(2, (await other.GetUnreadNotificationCountAsync()).Value);

        // The list projections are caller-relative too: read for one,
        // unread for the other, with the read time only on one's DTO.
        var forOne = Assert.Single((await s.Service.ListOrderNotificationsAsync(1, 20)).Items,
            x => x.Id == target.Id);
        Assert.True(forOne.IsRead);
        Assert.Equal(_time.Now.UtcDateTime, forOne.ReadAtUtc);
        var forTwo = Assert.Single((await other.ListOrderNotificationsAsync(1, 20)).Items,
            x => x.Id == target.Id);
        Assert.False(forTwo.IsRead);
        Assert.Null(forTwo.ReadAtUtc);

        // User two reads it too: now both badges agree, and there are
        // exactly two read rows — one per user.
        var markedTwo = await other.MarkOrderNotificationReadAsync(target.Id);
        Assert.True(markedTwo.IsSuccess, markedTwo.Failure?.Code);
        Assert.Equal(1, (await other.GetUnreadNotificationCountAsync()).Value);
        Assert.Equal(2, await ReadRowCountAsync());
    }

    [Fact]
    public async Task Marking_read_is_idempotent_per_user_and_the_first_read_time_stands()
    {
        var (s, _) = Build();
        await OrdersSeed.CreatePendingAsync(s, "pu-idem");
        var notification = Assert.Single((await s.Service.ListOrderNotificationsAsync(1, 20)).Items);

        var first = await s.Service.MarkOrderNotificationReadAsync(notification.Id);
        Assert.True(first.IsSuccess, first.Failure?.Code);
        Assert.Equal(_time.Now.UtcDateTime, first.Value!.ReadAtUtc);

        _time.Now = _time.Now.AddHours(1);
        var again = await s.Service.MarkOrderNotificationReadAsync(notification.Id);
        Assert.True(again.IsSuccess, again.Failure?.Code);
        Assert.Equal(first.Value.ReadAtUtc, again.Value!.ReadAtUtc);
        Assert.Equal(1, await ReadRowCountAsync()); // still exactly one row
        Assert.Equal(0, (await s.Service.GetUnreadNotificationCountAsync()).Value);
    }

    [Fact]
    public async Task A_users_read_rows_are_keyed_to_that_user_only()
    {
        var (s, other) = Build();
        await OrdersSeed.CreatePendingAsync(s, "pu-key");
        var notification = Assert.Single((await s.Service.ListOrderNotificationsAsync(1, 20)).Items);

        await s.Service.MarkOrderNotificationReadAsync(notification.Id);

        var row = Assert.Single(await _db.OrderNotificationReads.ToListAsync());
        Assert.Equal(notification.Id, row.NotificationId);
        Assert.Equal(_actorOne, row.UserId);
        Assert.Equal(_time.Now.UtcDateTime, row.ReadAtUtc);
        // The legacy tenant-wide stamp is no longer written (D-124).
        var stored = Assert.Single(await _db.OrderNotifications.IgnoreQueryFilters().ToListAsync());
        Assert.Null(stored.ReadAtUtc);
        _ = other;
    }
}
