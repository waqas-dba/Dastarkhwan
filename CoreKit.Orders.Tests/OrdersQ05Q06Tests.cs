using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Q-05/Q-06 (L3-09/L3-10 staff leg, L5-07/L5-09 session lifecycle):
/// walk-in counter sales need no name/mobile and cannot arrive by
/// WhatsApp; expiry never auto-cancels a live/unpaid sitting;
/// deactivated tables cannot open; waiter assignment is branch-true;
/// a refund reopening a closed sitting returns it to BillRequested.
/// </summary>
public sealed class OrdersQ05Q06Tests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeOrdersStaffMembershipChecker _membership = new();
    private readonly FakeBranchTableResolver _tableNames = new();

    public OrdersQ05Q06Tests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus,
        membership: _membership, tableNames: _tableNames);

    private static CreateStaffOrderRequest Staff(OrdersScenario s, string key,
        OrderType type, OrderChannel channel = OrderChannel.Staff,
        string name = "", string phone = "") =>
        OrdersSeed.StaffRequest(s, key, channel: channel, orderType: type) with
        {
            CustomerName = name,
            CustomerPhone = phone,
        };

    [Fact]
    public async Task WalkIn_without_name_or_mobile_is_a_counter_guest()
    {
        var s = Build();
        var result = await s.Service.CreateStaffOrderAsync(Staff(s, "q05-walkin", OrderType.WalkIn));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal("Counter guest", result.Value!.CustomerName);
        Assert.Equal("", result.Value.CustomerPhone);
        // No shared ""-phone customer record is minted.
        Assert.Equal(0, await _db.Customers.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Takeaway_without_name_or_mobile_is_refused()
    {
        var s = Build();
        var result = await s.Service.CreateStaffOrderAsync(Staff(s, "q05-takeaway", OrderType.Takeaway));
        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
    }

    [Fact]
    public async Task WhatsApp_walkIn_is_refused_plainly()
    {
        var s = Build();
        var result = await s.Service.CreateStaffOrderAsync(Staff(s, "q05-wa-walkin",
            OrderType.WalkIn, OrderChannel.WhatsApp, "Ali", "03001234567"));
        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Contains("cannot be a walk-in", result.Failure.Message);
    }

    [Fact]
    public async Task WalkIn_with_a_bad_mobile_is_still_refused()
    {
        var s = Build();
        var result = await s.Service.CreateStaffOrderAsync(Staff(s, "q05-bad-phone",
            OrderType.WalkIn, phone: "123"));
        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
    }

    private async Task<(OrdersScenario S, TableSessionDto Session, Guid TableId)> OpenSessionAsync()
    {
        var s = Build();
        var tableId = Guid.NewGuid();
        _tableNames.AddTable(s.TenantId, s.BranchId, tableId, "Table 4");
        var opened = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, tableId));
        Assert.True(opened.IsSuccess, opened.Failure?.Message);
        return (s, opened.Value!, tableId);
    }

    private async Task AddRoundAsync(OrdersScenario s, Guid sessionId, string key)
    {
        var added = await s.Service.AddSessionOrderAsync(sessionId,
            new CreateSessionOrderRequest(
                new[] { new OrderLineRequest(s.BurgerItemId, null, Array.Empty<Guid>(), 1) },
                OrdersSeed.PadKey(key)));
        Assert.True(added.IsSuccess, added.Failure?.Message);
    }

    [Fact]
    public async Task Expiry_with_unpaid_orders_moves_to_bill_requested_never_cancelled()
    {
        var (s, session, _) = await OpenSessionAsync();
        await AddRoundAsync(s, session.Id, "q06-round");
        // Past expiry, then a staff read touches it.
        var row = await _db.TableSessions.IgnoreQueryFilters().SingleAsync(x => x.Id == session.Id);
        row.ExpiresAtUtc = _time.Now.UtcDateTime.AddMinutes(-5);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var detail = await s.Service.GetTableSessionAsync(session.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Message);
        Assert.Equal(TableSessionStatus.BillRequested, detail.Value!.Session.Status);
        Assert.True(detail.Value.Bill.OutstandingAmount > 0);
    }

    [Fact]
    public async Task Expiry_of_an_empty_sitting_still_cancels()
    {
        var (s, session, _) = await OpenSessionAsync();
        var row = await _db.TableSessions.IgnoreQueryFilters().SingleAsync(x => x.Id == session.Id);
        row.ExpiresAtUtc = _time.Now.UtcDateTime.AddMinutes(-5);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var detail = await s.Service.GetTableSessionAsync(session.Id);
        Assert.Equal(TableSessionStatus.Cancelled, detail.Value!.Session.Status);
    }

    [Fact]
    public async Task A_deactivated_table_cannot_be_opened()
    {
        var s = Build();
        var tableId = Guid.NewGuid();
        _tableNames.AddTable(s.TenantId, s.BranchId, tableId, "Table 9");
        _tableNames.InactiveTables.Add(tableId);
        var opened = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, tableId));
        Assert.False(opened.IsSuccess);
        Assert.Equal("orders.not_found", opened.Failure!.Code);
    }

    [Fact]
    public async Task Waiter_from_another_branch_is_refused()
    {
        var s = Build();
        var tableId = Guid.NewGuid();
        _tableNames.AddTable(s.TenantId, s.BranchId, tableId, "Table 2");
        var waiter = Guid.NewGuid();
        _membership.AddMember(s.TenantId, waiter);
        _membership.BranchStaff = new() { (s.TenantId, Guid.NewGuid(), waiter) };
        var opened = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, tableId, WaiterUserId: waiter));
        Assert.False(opened.IsSuccess);
        Assert.Equal("orders.waiter_not_member", opened.Failure!.Code);
    }

    [Fact]
    public async Task Staff_session_add_snapshots_the_section()
    {
        var (s, session, tableId) = await OpenSessionAsync();
        _tableNames.Sections[tableId] = "Family hall";
        await AddRoundAsync(s, session.Id, "q06-section");
        var order = await _db.Orders.IgnoreQueryFilters().SingleAsync();
        Assert.Equal("Family hall", order.SectionNameSnapshot);
        Assert.Equal("Table 4", order.TableNameSnapshot);
    }

    [Fact]
    public async Task Refund_after_close_reopens_the_sitting_as_bill_requested()
    {
        var (s, session, _) = await OpenSessionAsync();
        await AddRoundAsync(s, session.Id, "q06-refund-round");
        var order = await _db.Orders.IgnoreQueryFilters().SingleAsync();
        // Drive the order to Completed + paid through the real paths
        // is long; seed the settled state directly, then close via
        // the service close rule.
        order.OrderStatus = OrderStatus.Completed;
        order.AmountPaid = order.Total;
        order.PaymentStatus = PaymentStatus.Paid;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var closed = await s.Service.CloseTableSessionAsync(session.Id, new CloseTableSessionRequest());
        Assert.True(closed.IsSuccess, closed.Failure?.Message);
        Assert.Equal(TableSessionStatus.Closed, closed.Value!.Status);

        var refund = await s.Service.RefundPaymentAsync(order.Id,
            new RefundOrderPaymentRequest(order.Total, OrderPaymentMethod.Cash,
                OrdersSeed.PadKey("q06-refund")));
        Assert.True(refund.IsSuccess, refund.Failure?.Message);
        var detail = await s.Service.GetTableSessionAsync(session.Id);
        Assert.Equal(TableSessionStatus.BillRequested, detail.Value!.Session.Status);
        Assert.True(detail.Value.Bill.OutstandingAmount > 0);
    }

    [Fact]
    public async Task Refund_after_close_with_new_live_sitting_is_plain_refusal_never_500()
    {
        // Q-06 review: reopening the closed sitting beside a new
        // live one would hit the one-live-session index and roll
        // the refund back as a 500. It must refuse plainly, record
        // nothing, and succeed once the new sitting is closed.
        var (s, session, tableId) = await OpenSessionAsync();
        await AddRoundAsync(s, session.Id, "q06-occupied-round");
        var order = await _db.Orders.IgnoreQueryFilters().SingleAsync();
        order.OrderStatus = OrderStatus.Completed;
        order.AmountPaid = order.Total;
        order.PaymentStatus = PaymentStatus.Paid;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var closed = await s.Service.CloseTableSessionAsync(session.Id, new CloseTableSessionRequest());
        Assert.True(closed.IsSuccess, closed.Failure?.Message);

        // A new party now occupies the table.
        var reopened = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, tableId));
        Assert.True(reopened.IsSuccess, reopened.Failure?.Message);

        var refund = await s.Service.RefundPaymentAsync(order.Id,
            new RefundOrderPaymentRequest(order.Total, OrderPaymentMethod.Cash,
                OrdersSeed.PadKey("q06-occupied-refund")));
        Assert.False(refund.IsSuccess);
        Assert.Equal("orders.refund_table_occupied", refund.Failure!.Code);
        Assert.Equal(409, refund.Failure.HttpStatus);
        Assert.Contains("Close the new sitting first", refund.Failure.Message);

        // Nothing recorded, nothing moved: no refund row, order
        // still settled, old sitting Closed, new sitting Open.
        _db.ChangeTracker.Clear();
        Assert.Equal(0, await _db.OrderPayments.IgnoreQueryFilters()
            .CountAsync(x => x.Status == PaymentStatus.Refunded));
        var orderRow = await _db.Orders.IgnoreQueryFilters().SingleAsync(x => x.Id == order.Id);
        Assert.Equal(0m, orderRow.AmountRefunded);
        Assert.Equal(TableSessionStatus.Closed,
            (await _db.TableSessions.IgnoreQueryFilters().SingleAsync(x => x.Id == session.Id)).Status);
        Assert.Equal(TableSessionStatus.Open,
            (await _db.TableSessions.IgnoreQueryFilters().SingleAsync(x => x.Id == reopened.Value!.Id)).Status);

        // Close the new (empty) sitting: the same refund now records
        // and reopens the old sitting as BillRequested.
        var closedNew = await s.Service.CloseTableSessionAsync(
            reopened.Value!.Id, new CloseTableSessionRequest());
        Assert.True(closedNew.IsSuccess, closedNew.Failure?.Message);
        var retry = await s.Service.RefundPaymentAsync(order.Id,
            new RefundOrderPaymentRequest(order.Total, OrderPaymentMethod.Cash,
                OrdersSeed.PadKey("q06-occupied-refund")));
        Assert.True(retry.IsSuccess, retry.Failure?.Message);
        var detail = await s.Service.GetTableSessionAsync(session.Id);
        Assert.Equal(TableSessionStatus.BillRequested, detail.Value!.Session.Status);
        Assert.True(detail.Value.Bill.OutstandingAmount > 0);
    }
}
