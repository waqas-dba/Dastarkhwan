using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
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

    /// <summary>A branch-only orders.view holder (D-153): the permission
    /// checker grants nothing tenant-wide, so only the branch guard's
    /// authorized set admits them — the narrowing under test.</summary>
    private OrderService BranchOnlyServiceFor(Guid actor, params Guid[] authorizedBranches)
        => OrdersSeed.Service(
            _db, _tenant, _time, actor, _stores, _lookup, _validator, _availability, _menuReader,
            new FakeOrdersPermissionChecker(), _tenantStatus, _settings,
            branchGuard: new FakeBranchAccessGuard()
                .GrantBranch(OrdersPermissionNames.View, authorizedBranches));

    /// <summary>Seeds a notification row directly (cross-branch / foreign
    /// tenant rows cannot be raised by placing orders in the scenario).</summary>
    private async Task<Guid> SeedNotificationAsync(Guid tenantId, Guid branchId)
    {
        var row = new OrderNotification
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Kind = OrderNotificationKind.NewOrder,
            OrderId = Guid.NewGuid(),
            OrderNumber = $"SEED-{Guid.NewGuid():N}"[..13],
            BranchId = branchId,
            Channel = OrderChannel.Staff,
            OrderType = OrderType.Takeaway,
            Total = 500m,
            Currency = "PKR",
            CreatedAtUtc = _time.Now.UtcDateTime,
            ReadAtUtc = null,
        };
        _db.OrderNotifications.Add(row);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return row.Id;
    }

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

    // -- Mark-all-read (lane-2 F-01): the set-based form of mark-read. --

    [Fact]
    public async Task Mark_all_marks_only_the_callers_visible_unread_and_returns_the_count()
    {
        var (s, _) = Build();
        await OrdersSeed.CreatePendingAsync(s, "ma-1");
        await OrdersSeed.CreatePendingAsync(s, "ma-2");
        await OrdersSeed.CreatePendingAsync(s, "ma-3");
        var page = await s.Service.ListOrderNotificationsAsync(1, 20);
        var preRead = page.Items[0];
        var markedOne = await s.Service.MarkOrderNotificationReadAsync(preRead.Id);
        Assert.True(markedOne.IsSuccess, markedOne.Failure?.Code);
        var firstReadAt = markedOne.Value!.ReadAtUtc;

        _time.Now = _time.Now.AddHours(1);
        var result = await s.Service.MarkAllOrderNotificationsReadAsync();
        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(2, result.Value);
        Assert.Equal(0, (await s.Service.GetUnreadNotificationCountAsync()).Value);

        var rows = await _db.OrderNotificationReads.ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal(_actorOne, r.UserId));
        // The pre-read row's first-read time stands; the newly marked
        // rows carry the mark-all time.
        Assert.Equal(firstReadAt,
            Assert.Single(rows, r => r.NotificationId == preRead.Id).ReadAtUtc);
        Assert.All(rows.Where(r => r.NotificationId != preRead.Id),
            r => Assert.Equal(_time.Now.UtcDateTime, r.ReadAtUtc));
        // The legacy tenant-wide stamp stays unwritten (D-124).
        Assert.All(await _db.OrderNotifications.IgnoreQueryFilters().ToListAsync(),
            n => Assert.Null(n.ReadAtUtc));
    }

    [Fact]
    public async Task Mark_all_leaves_the_other_user_unaffected()
    {
        var (s, other) = Build();
        await OrdersSeed.CreatePendingAsync(s, "ma-other-1");
        await OrdersSeed.CreatePendingAsync(s, "ma-other-2");

        var result = await s.Service.MarkAllOrderNotificationsReadAsync();
        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(2, result.Value);

        Assert.Equal(2, (await other.GetUnreadNotificationCountAsync()).Value);
        Assert.All((await other.ListOrderNotificationsAsync(1, 20)).Items,
            x => Assert.False(x.IsRead));
        Assert.DoesNotContain(await _db.OrderNotificationReads.ToListAsync(),
            r => r.UserId == _actorTwo);

        // User two's own mark-all then returns the full count.
        var otherResult = await other.MarkAllOrderNotificationsReadAsync();
        Assert.True(otherResult.IsSuccess, otherResult.Failure?.Code);
        Assert.Equal(2, otherResult.Value);
        Assert.Equal(0, (await other.GetUnreadNotificationCountAsync()).Value);
        Assert.Equal(4, await ReadRowCountAsync());
    }

    [Fact]
    public async Task Mark_all_is_idempotent()
    {
        var (s, _) = Build();
        // Empty inbox: marks nothing, returns 0.
        var empty = await s.Service.MarkAllOrderNotificationsReadAsync();
        Assert.True(empty.IsSuccess, empty.Failure?.Code);
        Assert.Equal(0, empty.Value);

        await OrdersSeed.CreatePendingAsync(s, "ma-idem-1");
        await OrdersSeed.CreatePendingAsync(s, "ma-idem-2");
        Assert.Equal(2, (await s.Service.MarkAllOrderNotificationsReadAsync()).Value);
        var timesBefore = (await _db.OrderNotificationReads.ToListAsync())
            .ToDictionary(r => r.NotificationId, r => r.ReadAtUtc);

        _time.Now = _time.Now.AddHours(1);
        var again = await s.Service.MarkAllOrderNotificationsReadAsync();
        Assert.True(again.IsSuccess, again.Failure?.Code);
        Assert.Equal(0, again.Value);
        Assert.Equal(2, await ReadRowCountAsync());
        Assert.Equal(timesBefore, (await _db.OrderNotificationReads.ToListAsync())
            .ToDictionary(r => r.NotificationId, r => r.ReadAtUtc));
    }

    [Fact]
    public async Task Mark_all_count_is_truthful()
    {
        var (s, _) = Build();
        await OrdersSeed.CreatePendingAsync(s, "ma-truth-1");
        await OrdersSeed.CreatePendingAsync(s, "ma-truth-2");
        await OrdersSeed.CreatePendingAsync(s, "ma-truth-3");
        var target = (await s.Service.ListOrderNotificationsAsync(1, 20)).Items[0];
        await s.Service.MarkOrderNotificationReadAsync(target.Id);

        var unreadBefore = (await s.Service.GetUnreadNotificationCountAsync()).Value;
        var rowsBefore = await ReadRowCountAsync();
        var result = await s.Service.MarkAllOrderNotificationsReadAsync();
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var unreadAfter = (await s.Service.GetUnreadNotificationCountAsync()).Value;
        var rowsAfter = await ReadRowCountAsync();

        Assert.Equal(unreadBefore - unreadAfter, result.Value);
        Assert.Equal(rowsAfter - rowsBefore, result.Value);
        Assert.Equal(2, result.Value);
    }

    [Fact]
    public async Task Mark_all_marks_only_authorized_branches()
    {
        var (s, other) = Build();
        await OrdersSeed.CreatePendingAsync(s, "ma-branch-1");
        await OrdersSeed.CreatePendingAsync(s, "ma-branch-2");
        var otherBranchId = Guid.NewGuid();
        var foreignBranchRow1 = await SeedNotificationAsync(s.TenantId, otherBranchId);
        var foreignBranchRow2 = await SeedNotificationAsync(s.TenantId, otherBranchId);

        var branchOnly = BranchOnlyServiceFor(_actorOne, s.BranchId);
        // A branchId outside the authorized set intersects to nothing:
        // 0, never a 403 (the list's behaviour).
        var outside = await branchOnly.MarkAllOrderNotificationsReadAsync(otherBranchId);
        Assert.True(outside.IsSuccess, outside.Failure?.Code);
        Assert.Equal(0, outside.Value);

        var result = await branchOnly.MarkAllOrderNotificationsReadAsync();
        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(2, result.Value);
        // The branch-only badge is clear; the other branch's rows have
        // no read row for the caller and still project unread tenant-wide.
        Assert.Equal(0, (await branchOnly.GetUnreadNotificationCountAsync()).Value);
        var readIds = (await _db.OrderNotificationReads.ToListAsync())
            .Select(r => r.NotificationId).ToHashSet();
        Assert.DoesNotContain(foreignBranchRow1, readIds);
        Assert.DoesNotContain(foreignBranchRow2, readIds);
        var tenantWide = await s.Service.ListOrderNotificationsAsync(1, 20);
        Assert.All(tenantWide.Items.Where(x => x.BranchId == otherBranchId),
            x => Assert.False(x.IsRead));
        Assert.All(tenantWide.Items.Where(x => x.BranchId == s.BranchId),
            x => Assert.True(x.IsRead));

        // The branch filter narrows to exactly that branch's new rows.
        await SeedNotificationAsync(s.TenantId, s.BranchId);
        var filtered = await branchOnly.MarkAllOrderNotificationsReadAsync(s.BranchId);
        Assert.True(filtered.IsSuccess, filtered.Failure?.Code);
        Assert.Equal(1, filtered.Value);
        Assert.Equal(0,
            (await branchOnly.MarkAllOrderNotificationsReadAsync(otherBranchId)).Value);

        // A tenant-wide caller (other user, no branch restriction)
        // marks every branch: 3 in the scenario branch + 2 outside.
        var all = await other.MarkAllOrderNotificationsReadAsync();
        Assert.True(all.IsSuccess, all.Failure?.Code);
        Assert.Equal(5, all.Value);
    }

    [Fact]
    public async Task Mark_all_does_not_touch_another_tenants_notifications()
    {
        var (s, _) = Build();
        await OrdersSeed.CreatePendingAsync(s, "ma-foreign");
        var foreignId = await SeedNotificationAsync(Guid.NewGuid(), s.BranchId);

        var result = await s.Service.MarkAllOrderNotificationsReadAsync();
        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(1, result.Value);
        Assert.DoesNotContain(await _db.OrderNotificationReads.ToListAsync(),
            r => r.NotificationId == foreignId);
        var foreign = Assert.Single(
            await _db.OrderNotifications.IgnoreQueryFilters().ToListAsync(),
            n => n.Id == foreignId);
        Assert.Null(foreign.ReadAtUtc);
    }

    [Fact]
    public async Task Mark_all_without_orders_view_is_forbidden()
    {
        var (s, _) = Build();
        await OrdersSeed.CreatePendingAsync(s, "ma-denied");
        var denied = OrdersSeed.Service(_db, _tenant, _time, _actorOne, _stores, _lookup,
            _validator, _availability, _menuReader, new FakeOrdersPermissionChecker(),
            _tenantStatus, _settings);

        var result = await denied.MarkAllOrderNotificationsReadAsync();
        Assert.False(result.IsSuccess);
        Assert.Equal("orders.forbidden", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        Assert.Equal(0, await ReadRowCountAsync());
    }

    [Fact]
    public async Task Mark_all_actorless_system_call_marks_nothing()
    {
        var (s, _) = Build();
        await OrdersSeed.CreatePendingAsync(s, "ma-actorless");
        var actorless = OrdersSeed.Service(_db, _tenant, _time, _actorOne, _stores, _lookup,
            _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings,
            actorless: true);

        // No actor outside a system scope: refused like every other op.
        var refused = await actorless.MarkAllOrderNotificationsReadAsync();
        Assert.False(refused.IsSuccess);
        Assert.Equal(403, refused.Failure!.HttpStatus);

        // Inside a system scope there is no user to key read rows to:
        // success, 0 marked, nothing persisted (mark-read precedent).
        using (OrdersSystemCall.Begin())
        {
            var result = await actorless.MarkAllOrderNotificationsReadAsync();
            Assert.True(result.IsSuccess, result.Failure?.Code);
            Assert.Equal(0, result.Value);
        }
        Assert.Equal(0, await ReadRowCountAsync());
        Assert.Equal(1, (await s.Service.GetUnreadNotificationCountAsync()).Value);
    }

    /// <summary>Lane-2 F-04: D-153 branch filtering of list/count/
    /// mark-one for a branch-only holder (previously code-verified
    /// only — the harness never passed a branch guard).</summary>
    [Fact]
    public async Task Branch_only_holder_sees_counts_and_marks_only_authorized_branches()
    {
        var (s, _) = Build();
        await OrdersSeed.CreatePendingAsync(s, "f04-1");
        var otherBranchId = Guid.NewGuid();
        var otherBranchRow = await SeedNotificationAsync(s.TenantId, otherBranchId);
        await SeedNotificationAsync(s.TenantId, otherBranchId);

        var branchOnly = BranchOnlyServiceFor(_actorOne, s.BranchId);
        var page = await branchOnly.ListOrderNotificationsAsync(1, 20);
        Assert.Equal(1, page.TotalCount);
        Assert.All(page.Items, x => Assert.Equal(s.BranchId, x.BranchId));
        // Explicitly filtering to the unauthorized branch shows nothing.
        var filtered = await branchOnly.ListOrderNotificationsAsync(1, 20, otherBranchId);
        Assert.Equal(0, filtered.TotalCount);
        Assert.Empty(filtered.Items);
        Assert.Equal(1, (await branchOnly.GetUnreadNotificationCountAsync()).Value);

        // Mark-one outside the authorized branches is forbidden...
        var foreignMark = await branchOnly.MarkOrderNotificationReadAsync(otherBranchRow);
        Assert.False(foreignMark.IsSuccess);
        Assert.Equal("orders.forbidden", foreignMark.Failure!.Code);
        Assert.Equal(403, foreignMark.Failure.HttpStatus);
        // ...mark-one inside works and clears the branch badge.
        var own = Assert.Single(page.Items);
        var marked = await branchOnly.MarkOrderNotificationReadAsync(own.Id);
        Assert.True(marked.IsSuccess, marked.Failure?.Code);
        Assert.Equal(0, (await branchOnly.GetUnreadNotificationCountAsync()).Value);
        Assert.DoesNotContain(await _db.OrderNotificationReads.ToListAsync(),
            r => r.NotificationId == otherBranchRow);

        // No authorized branches at all: empty list, result ops 403.
        var none = BranchOnlyServiceFor(_actorOne);
        Assert.Equal(0, (await none.ListOrderNotificationsAsync(1, 20)).TotalCount);
        var count = await none.GetUnreadNotificationCountAsync();
        Assert.False(count.IsSuccess);
        Assert.Equal(403, count.Failure!.HttpStatus);
        var markAll = await none.MarkAllOrderNotificationsReadAsync();
        Assert.False(markAll.IsSuccess);
        Assert.Equal(403, markAll.Failure!.HttpStatus);
    }
}
