using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Dine-in / QR plane completion (D-126, B-12..B-15): the public running
/// bill keyed by the table QR token, waiter reassignment, lazy session
/// expiry, and the soft duplicate flag. Same harness shape as
/// OrdersTableSessionTests / OrdersDineInPlacementTests.
/// </summary>
public sealed class OrdersDineInRound4Tests : IDisposable
{
    private const string Token = "table-token-1";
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
    private readonly FakeOrdersStaffMembershipChecker _membership = new();
    private readonly FakeTableContextResolver _tableContexts = new();
    private readonly Guid _tableId = Guid.NewGuid();

    public OrdersDineInRound4Tests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings, _membership, _tableContexts);

    private async Task<TableSessionDto> OpenAsync(OrdersScenario s, Guid? tableId = null)
    {
        var result = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, tableId ?? _tableId, CustomerName: "Family", CustomerPhone: "03001234567"));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    private static CreateSessionOrderRequest SessionOrder(OrdersScenario s, string key, int quantity = 1)
        => new(
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, quantity) },
            IdempotencyKey: OrdersSeed.PadKey(key));

    private async Task<OrderDetailDto> AddAsync(OrdersScenario s, Guid sessionId, string key, int quantity = 1)
    {
        var result = await s.Service.AddSessionOrderAsync(sessionId, SessionOrder(s, key, quantity));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    private void RegisterToken(OrdersScenario s)
        => _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);

    private void RegisterWaiterToken(OrdersScenario s)
        => _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId,
            verification: new BranchDineInVerificationDto(s.BranchId,
                DineInVerificationAreaModes.Disabled, DineInVerificationPolicies.QrOnly,
                null, null, null, null, 100, DineInActivationModes.WaiterActivation));

    // ------------------------------------------------------------------ B-12

    [Fact]
    public async Task B9_session_state_is_none_then_open_and_null_for_bad_token()
    {
        var s = Build();
        // Waiter-activation branch (E-01): state is a pure read —
        // null until staff open. Scan-mode auto-open is pinned in
        // OrdersScanAndOrderTests.
        RegisterWaiterToken(s);
        Assert.Null(await s.Service.GetPublicTableSessionStateAsync(Token));
        Assert.Null(await s.Service.GetPublicTableSessionStateAsync("no-such-token"));
        await OpenAsync(s);
        Assert.Equal(TableSessionStatus.Open,
            await s.Service.GetPublicTableSessionStateAsync(Token));
    }

    [Fact]
    public async Task PublicBill_MatchesStaffBillTotals_AndCarriesNoIds()
    {
        _settings.TaxRatePercent = 10m;
        var s = Build();
        RegisterToken(s);
        var session = await OpenAsync(s);
        await AddAsync(s, session.Id, "pb-1", quantity: 2);
        await AddAsync(s, session.Id, "pb-2", quantity: 1);

        var staff = await s.Service.GetTableSessionAsync(session.Id);
        Assert.True(staff.IsSuccess, staff.Failure?.Code);
        var bill = await s.Service.GetPublicTableSessionBillAsync(new PublicTableBillRequest(Token));
        Assert.True(bill.IsSuccess, bill.Failure?.Code);
        Assert.Equal(TableSessionStatus.Open, bill.Value!.Status);
        Assert.Equal(2, bill.Value.Orders.Count);
        Assert.Equal(staff.Value!.Bill.Subtotal, bill.Value.Subtotal);
        Assert.Equal(staff.Value.Bill.TaxAmount, bill.Value.TaxAmount);
        Assert.Equal(staff.Value.Bill.Total, bill.Value.Total);
        Assert.Equal(staff.Value.Bill.OutstandingAmount, bill.Value.OutstandingAmount);
        Assert.Equal(1650m, bill.Value.Total);
        // Id-free projection: the order lines carry numbers, never Guids —
        // the DTO shape itself has no Id property (compile-time discipline),
        // asserted here on the values that DO cross.
        Assert.All(bill.Value.Orders, o => Assert.False(string.IsNullOrWhiteSpace(o.OrderNumber)));
    }

    [Fact]
    public async Task PublicBill_BadTokenNoSessionAndClosedSession_CollapseIdentically()
    {
        var s = Build();
        RegisterToken(s);

        var badToken = await s.Service.GetPublicTableSessionBillAsync(new PublicTableBillRequest("no-such-token"));
        var noSession = await s.Service.GetPublicTableSessionBillAsync(new PublicTableBillRequest(Token));
        var session = await OpenAsync(s);
        var cancelled = await s.Service.CancelTableSessionAsync(session.Id,
            new CancelTableSessionRequest("Opened by mistake"));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Code);
        // E-08: an EMPTY cancelled shell has no final bill — it still
        // collapses. (A terminal sitting that carried orders answers
        // its final bill instead; see OrdersGuestBillE08Tests.)
        var closedSession = await s.Service.GetPublicTableSessionBillAsync(new PublicTableBillRequest(Token));

        foreach (var failure in new[] { badToken, noSession, closedSession })
        {
            Assert.False(failure.IsSuccess);
            Assert.Equal("orders.not_found", failure.Failure!.Code);
            Assert.Equal(404, failure.Failure.HttpStatus);
            Assert.Equal("The store or branch could not be found.", failure.Failure.Message);
        }
    }

    // ------------------------------------------------------------------ B-13

    [Fact]
    public async Task AssignWaiter_ReassignsMidService_AndRecordsTheAudit()
    {
        var s = Build();
        var session = await OpenAsync(s);
        Assert.Null(session.WaiterUserId);
        var waiter = Guid.NewGuid();
        _membership.AddMember(s.TenantId, waiter);

        var assigned = await s.Service.AssignSessionWaiterAsync(session.Id,
            new AssignSessionWaiterRequest(waiter));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Code);
        Assert.Equal(waiter, assigned.Value!.WaiterUserId);
        Assert.NotNull(assigned.Value.WaiterAssignedAtUtc);
        Assert.Equal(_actor, assigned.Value.WaiterAssignedByUserId);

        // Reassign to another member, then unassign (null clears all three).
        var waiter2 = Guid.NewGuid();
        _membership.AddMember(s.TenantId, waiter2);
        var reassigned = await s.Service.AssignSessionWaiterAsync(session.Id,
            new AssignSessionWaiterRequest(waiter2));
        Assert.True(reassigned.IsSuccess, reassigned.Failure?.Code);
        Assert.Equal(waiter2, reassigned.Value!.WaiterUserId);
        var cleared = await s.Service.AssignSessionWaiterAsync(session.Id,
            new AssignSessionWaiterRequest(null));
        Assert.True(cleared.IsSuccess, cleared.Failure?.Code);
        Assert.Null(cleared.Value!.WaiterUserId);
        Assert.Null(cleared.Value.WaiterAssignedAtUtc);
        Assert.Null(cleared.Value.WaiterAssignedByUserId);
    }

    [Fact]
    public async Task AssignWaiter_NonMemberRefused_AndClosedSessionRefused()
    {
        var s = Build();
        var session = await OpenAsync(s);
        var nonMember = await s.Service.AssignSessionWaiterAsync(session.Id,
            new AssignSessionWaiterRequest(Guid.NewGuid()));
        Assert.False(nonMember.IsSuccess);
        Assert.Equal("orders.waiter_not_member", nonMember.Failure!.Code);
        Assert.Equal(400, nonMember.Failure.HttpStatus);

        // An empty session closes cleanly; assignment after close is refused.
        var closed = await s.Service.CloseTableSessionAsync(session.Id, new CloseTableSessionRequest());
        Assert.True(closed.IsSuccess, closed.Failure?.Code);
        var waiter = Guid.NewGuid();
        _membership.AddMember(s.TenantId, waiter);
        var afterClose = await s.Service.AssignSessionWaiterAsync(session.Id,
            new AssignSessionWaiterRequest(waiter));
        Assert.False(afterClose.IsSuccess);
        Assert.Equal("orders.invalid_transition", afterClose.Failure!.Code);
        Assert.Equal(409, afterClose.Failure.HttpStatus);
    }

    // ------------------------------------------------------------------ B-14

    [Fact]
    public async Task Open_SetsExpiresAtUtcFromTheConfiguredLifetime()
    {
        _settings.TableSessionLifetimeHours = 3;
        var s = Build();
        var session = await OpenAsync(s);
        Assert.Equal(_time.Now.UtcDateTime.AddHours(3), session.ExpiresAtUtc);
    }

    [Fact]
    public async Task ExpiredSession_AutoCancelsOnNextTouch_FreesTheTable_AndItsOrderStaysPayable()
    {
        _settings.TableSessionLifetimeHours = 1;
        var s = Build();
        RegisterToken(s);
        var session = await OpenAsync(s);
        var order = await AddAsync(s, session.Id, "exp-1");

        // One minute before expiry the session is untouched.
        _time.Now = _time.Now.AddMinutes(59);
        var alive = await s.Service.GetTableSessionAsync(session.Id);
        Assert.Equal(TableSessionStatus.Open, alive.Value!.Session.Status);

        // Past expiry: the next touch auto-cancels with the system reason.
        _time.Now = _time.Now.AddMinutes(2);
        var touched = await s.Service.GetTableSessionAsync(session.Id);
        Assert.True(touched.IsSuccess, touched.Failure?.Code);
        Assert.Equal(TableSessionStatus.Cancelled, touched.Value!.Session.Status);
        var row = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
            .FirstAsync(x => x.Id == session.Id);
        Assert.Equal("Session expired.", row.CancelReason);

        // E-08: the expired sitting's FINAL bill stays readable by the
        // table-token holder inside the bounded window — its order and
        // outstanding survive the expiry (the old collapse is gone).
        var bill = await s.Service.GetPublicTableSessionBillAsync(new PublicTableBillRequest(Token));
        Assert.True(bill.IsSuccess, bill.Failure?.Code);
        Assert.Equal(TableSessionStatus.Cancelled, bill.Value!.Status);
        Assert.True(bill.Value.IsFinal);
        Assert.Single(bill.Value.Orders);
        Assert.Equal(bill.Value.Total, bill.Value.OutstandingAmount);

        // The table is free for a new session.
        var reopened = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Next", CustomerPhone: "03001234567"));
        Assert.True(reopened.IsSuccess, reopened.Failure?.Code);

        // The expired session's unsettled order remains visible + payable.
        var visible = await s.Service.GetOrderAsync(order.Id);
        Assert.True(visible.IsSuccess, visible.Failure?.Code);
        var paid = await s.Service.RecordPaymentAsync(order.Id,
            new RecordOrderPaymentRequest(order.Total, OrderPaymentMethod.Cash, "exp-1-pay"));
        Assert.True(paid.IsSuccess, paid.Failure?.Code);
        Assert.Equal(PaymentStatus.Paid, paid.Value!.PaymentStatus);
    }

    [Fact]
    public async Task ExpiredSession_QrPlacementAnswersTableNotOpen()
    {
        _settings.TableSessionLifetimeHours = 1;
        var s = Build();
        // Waiter mode (E-01): an expired sitting refuses the QR
        // placement (S-04 orders.table_not_open) until staff open a
        // new one. In scan mode the
        // same send opens a fresh sitting instead (pinned in
        // OrdersScanAndOrderTests).
        RegisterWaiterToken(s);
        await OpenAsync(s);
        _time.Now = _time.Now.AddHours(2);
        var placed = await s.Service.PlacePublicDineInOrderAsync(new PublicDineInOrderRequest(
            Token,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Guest", CustomerPhone: "03007654321", IdempotencyKey: "exp-qr-1--------", ExpectedTotal: 500m));
        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.table_not_open", placed.Failure!.Code);
        Assert.Empty(await _db.Orders.IgnoreQueryFilters().AsNoTracking().ToListAsync());
    }

    // ------------------------------------------------------------------ B-15

    [Fact]
    public async Task Duplicate_IdenticalOrderInsideWindow_IsFlaggedOnDetailAndNotification_ButPlaced()
    {
        var s = Build();
        var first = await OrdersSeed.CreatePendingAsync(s, "dup-1");
        Assert.False(first.IsPossibleDuplicate);

        var second = await OrdersSeed.CreatePendingAsync(s, "dup-2");
        Assert.True(second.IsPossibleDuplicate);

        // The flag rides the NewOrder notification for the second order.
        var inbox = await s.Service.ListOrderNotificationsAsync(1, 20);
        var note = Assert.Single(inbox.Items, n => n.OrderId == second.Id);
        Assert.True(note.IsPossibleDuplicate);
        var firstNote = Assert.Single(inbox.Items, n => n.OrderId == first.Id);
        Assert.False(firstNote.IsPossibleDuplicate);
    }

    [Fact]
    public async Task Duplicate_DifferentLineSetOrOutsideWindow_IsNotFlagged()
    {
        var s = Build();
        await OrdersSeed.CreatePendingAsync(s, "win-1");
        // Different quantity = different line set.
        var different = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "win-2", quantity: 3));
        Assert.True(different.IsSuccess, different.Failure?.Code);
        Assert.False(different.Value!.IsPossibleDuplicate);
        // Identical to the first, but 11 minutes later: outside the window.
        _time.Now = _time.Now.AddMinutes(11);
        var late = await OrdersSeed.CreatePendingAsync(s, "win-3");
        Assert.False(late.IsPossibleDuplicate);
    }
}
