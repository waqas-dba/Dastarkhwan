using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Dine-in table sessions (D-121, F5 — PRD §2.4/§6; amends D-004): staff
/// opens a session, orders join it, the running bill sums the orders'
/// frozen F1 snapshots, and the session closes only when every order is
/// terminal AND settled. One live session per table; a foreign tenant's
/// session is invisible on every operation. Same harness shape as
/// OrdersNotificationTests.
/// COMPILE-VERIFIED ONLY — first executed verdict is CI.
/// </summary>
public sealed class OrdersTableSessionTests : IDisposable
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
    private readonly FakeOrdersStaffMembershipChecker _membership = new();
    private readonly Guid _tableId = Guid.NewGuid();

    public OrdersTableSessionTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker? permissions = null) => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        permissions ?? _permissions, _tenantStatus, _settings, _membership);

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

    private static async Task<OrderDetailDto> TransitionAsync(OrdersScenario s, OrderDetailDto order,
        OrderStatus target, string? reason = null)
    {
        var result = await s.Service.TransitionAsync(order.Id,
            new OrderTransitionRequest(TargetStatus: target, Reason: reason, ExpectedConcurrencyStamp: order.ConcurrencyStamp));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    /// <summary>Drives a session order to Completed: confirm → prepare →
    /// ready → handed over (served to the table) → complete.</summary>
    private static async Task<OrderDetailDto> CompleteAsync(OrdersScenario s, OrderDetailDto order)
    {
        order = await TransitionAsync(s, order, OrderStatus.Confirmed);
        order = await TransitionAsync(s, order, OrderStatus.Preparing);
        order = await TransitionAsync(s, order, OrderStatus.Ready);
        var handed = await s.Service.AdvanceFulfillmentAsync(order.Id,
            new AdvanceFulfillmentRequest(TargetStatus: FulfillmentStatus.HandedOver, ExpectedConcurrencyStamp: order.ConcurrencyStamp));
        Assert.True(handed.IsSuccess, handed.Failure?.Code);
        return await TransitionAsync(s, handed.Value!, OrderStatus.Completed);
    }

    private static async Task PayAsync(OrdersScenario s, OrderDetailDto order, string key)
    {
        var result = await s.Service.RecordPaymentAsync(order.Id,
            new RecordOrderPaymentRequest(order.Total, OrderPaymentMethod.Cash, key));
        Assert.True(result.IsSuccess, result.Failure?.Code);
    }

    [Fact]
    public async Task StaffOpensSession_AndItCarriesTheOpener()
    {
        var s = Build();
        var session = await OpenAsync(s);
        Assert.Equal(TableSessionStatus.Open, session.Status);
        Assert.Equal(_tableId, session.TableId);
        Assert.Equal(s.BranchId, session.BranchId);
        Assert.Equal(_actor, session.OpenedByUserId);
        Assert.Equal("Family", session.CustomerName);
        Assert.Equal("+923001234567", session.CustomerPhone);
    }

    [Fact]
    public async Task SecondLiveSessionOnSameTable_IsSessionAlreadyOpen()
    {
        var s = Build();
        await OpenAsync(s);
        var second = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, _tableId));
        Assert.False(second.IsSuccess);
        Assert.Equal("orders.session_already_open", second.Failure!.Code);
        Assert.Equal(409, second.Failure.HttpStatus);
        // A different table is unaffected.
        var other = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, Guid.NewGuid()));
        Assert.True(other.IsSuccess, other.Failure?.Code);
    }

    [Fact]
    public async Task OpenWithNonMemberWaiter_IsWaiterNotMember()
    {
        var s = Build();
        var result = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, WaiterUserId: Guid.NewGuid()));
        Assert.False(result.IsSuccess);
        Assert.Equal("orders.waiter_not_member", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);

        var waiter = Guid.NewGuid();
        _membership.AddMember(s.TenantId, waiter);
        var ok = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, WaiterUserId: waiter));
        Assert.True(ok.IsSuccess, ok.Failure?.Code);
        Assert.Equal(waiter, ok.Value!.WaiterUserId);
    }

    [Fact]
    public async Task OpenOnIneligibleBranch_IsChannelNotEligible()
    {
        var s = Build();
        _availability.IneligibleChannels.Add(BranchChannel.DineIn);
        var result = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, _tableId));
        Assert.False(result.IsSuccess);
        Assert.Equal("orders.channel_not_in_plan", result.Failure!.Code);
    }

    [Fact]
    public async Task RunningBill_SumsTheSessionOrdersFrozenSnapshots()
    {
        // 10% tax, no delivery fee relevance (dine-in never carries one).
        _settings.TaxRatePercent = 10m;
        var s = Build();
        var session = await OpenAsync(s);
        // Fake validator: 500 per burger line unit. Order 1: qty 2 → 1000
        // subtotal, tax 100 → total 1100. Order 2: qty 1 → 500, tax 50 → 550.
        var first = await AddAsync(s, session.Id, "bill-1", quantity: 2);
        var second = await AddAsync(s, session.Id, "bill-2", quantity: 1);
        Assert.Equal(1100m, first.Total);
        Assert.Equal(550m, second.Total);
        Assert.Equal(session.Id, first.TableSessionId);
        Assert.Equal(_tableId, first.TableId);
        Assert.Equal(OrderType.DineIn, first.OrderType);

        // A settings change after placement must NOT move the running bill.
        _settings.TaxRatePercent = 25m;
        var detail = await s.Service.GetTableSessionAsync(session.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        var bill = detail.Value!.Bill;
        Assert.Equal(2, bill.Orders.Count);
        Assert.Equal(1500m, bill.Subtotal);
        Assert.Equal(150m, bill.TaxAmount);
        Assert.Equal(0m, bill.DeliveryCharge);
        Assert.Equal(1650m, bill.Total);
        Assert.Equal(1650m, bill.OutstandingAmount);
    }

    [Fact]
    public async Task Close_BlockedWhileAnOrderIsUnpaidOrNonTerminal_ThenSucceedsAfterSettlement()
    {
        var s = Build();
        var session = await OpenAsync(s);
        var order = await AddAsync(s, session.Id, "close-1");

        // Non-terminal AND unpaid.
        var blocked = await s.Service.CloseTableSessionAsync(session.Id, new CloseTableSessionRequest());
        Assert.False(blocked.IsSuccess);
        Assert.Equal("orders.session_not_settled", blocked.Failure!.Code);
        Assert.Equal(409, blocked.Failure.HttpStatus);

        // Terminal but still unpaid: still blocked.
        order = await CompleteAsync(s, order);
        var stillBlocked = await s.Service.CloseTableSessionAsync(session.Id, new CloseTableSessionRequest());
        Assert.False(stillBlocked.IsSuccess);
        Assert.Equal("orders.session_not_settled", stillBlocked.Failure!.Code);

        await PayAsync(s, order, "close-1-pay");
        var closed = await s.Service.CloseTableSessionAsync(session.Id, new CloseTableSessionRequest());
        Assert.True(closed.IsSuccess, closed.Failure?.Code);
        Assert.Equal(TableSessionStatus.Closed, closed.Value!.Status);
        Assert.NotNull(closed.Value.ClosedAtUtc);
        // The closed-by actor is recorded on the row.
        var row = await _db.TableSessions.IgnoreQueryFilters().FirstAsync(x => x.Id == session.Id);
        Assert.Equal(_actor, row.ClosedByUserId);
        Assert.Equal(row.ClosedAtUtc, closed.Value.ClosedAtUtc);
    }

    [Fact]
    public async Task AddToBillRequestedOrClosedSession_IsRejected()
    {
        var s = Build();
        var session = await OpenAsync(s);
        var order = await AddAsync(s, session.Id, "states-1");
        var billed = await s.Service.RequestSessionBillAsync(session.Id);
        Assert.True(billed.IsSuccess, billed.Failure?.Code);
        Assert.Equal(TableSessionStatus.BillRequested, billed.Value!.Status);
        Assert.NotNull(billed.Value.BillRequestedAtUtc);

        var addBilled = await s.Service.AddSessionOrderAsync(session.Id, SessionOrder(s, "states-2"));
        Assert.False(addBilled.IsSuccess);
        Assert.Equal("orders.session_not_open", addBilled.Failure!.Code);
        Assert.Equal(409, addBilled.Failure.HttpStatus);

        order = await CompleteAsync(s, order);
        await PayAsync(s, order, "states-1-pay");
        var closed = await s.Service.CloseTableSessionAsync(session.Id, new CloseTableSessionRequest());
        Assert.True(closed.IsSuccess, closed.Failure?.Code);
        var addClosed = await s.Service.AddSessionOrderAsync(session.Id, SessionOrder(s, "states-3"));
        Assert.False(addClosed.IsSuccess);
        Assert.Equal("orders.session_not_open", addClosed.Failure!.Code);
    }

    [Fact]
    public async Task Reopen_BillRequestedSession_GuestsAddAnotherRound_ThenBillAgainAndSettle()
    {
        // MVP-08: BillRequested is no longer one-way. Reopen → add a round
        // on the SAME bill → request bill again → settle → close.
        var s = Build();
        var session = await OpenAsync(s);

        // An Open session cannot "reopen" — it is already ordering.
        var reopenOpen = await s.Service.ReopenTableSessionAsync(session.Id);
        Assert.False(reopenOpen.IsSuccess);
        Assert.Equal("orders.invalid_transition", reopenOpen.Failure!.Code);
        Assert.Equal(409, reopenOpen.Failure.HttpStatus);

        var first = await AddAsync(s, session.Id, "reopen-1");
        var billed = await s.Service.RequestSessionBillAsync(session.Id);
        Assert.True(billed.IsSuccess, billed.Failure?.Code);
        Assert.NotNull(billed.Value!.BillRequestedAtUtc);

        var reopened = await s.Service.ReopenTableSessionAsync(session.Id);
        Assert.True(reopened.IsSuccess, reopened.Failure?.Code);
        Assert.Equal(TableSessionStatus.Open, reopened.Value!.Status);
        Assert.Null(reopened.Value.BillRequestedAtUtc);
        Assert.NotEqual(billed.Value.ConcurrencyStamp, reopened.Value.ConcurrencyStamp);

        // The next round joins the same session/bill.
        var second = await AddAsync(s, session.Id, "reopen-2");
        var detail = await s.Service.GetTableSessionAsync(session.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        Assert.Equal(2, detail.Value!.Bill.Orders.Count);
        Assert.Equal(first.Total + second.Total, detail.Value.Bill.Total);

        // Bill again stamps afresh; settle both rounds and close.
        var billedAgain = await s.Service.RequestSessionBillAsync(session.Id);
        Assert.True(billedAgain.IsSuccess, billedAgain.Failure?.Code);
        Assert.NotNull(billedAgain.Value!.BillRequestedAtUtc);
        await PayAsync(s, await CompleteAsync(s, first), "reopen-1-pay");
        await PayAsync(s, await CompleteAsync(s, second), "reopen-2-pay");
        var closed = await s.Service.CloseTableSessionAsync(session.Id, new CloseTableSessionRequest());
        Assert.True(closed.IsSuccess, closed.Failure?.Code);

        // A closed session can never reopen.
        var reopenClosed = await s.Service.ReopenTableSessionAsync(session.Id);
        Assert.False(reopenClosed.IsSuccess);
        Assert.Equal("orders.invalid_transition", reopenClosed.Failure!.Code);
    }

    [Fact]
    public async Task Add_SessionFlipsToBillRequestedDuringPlacement_IsRejectedByTheInPlacementBackstop()
    {
        // D-121 review fix-up (L-1): the race the pre-check cannot close —
        // the session is Open when AddSessionOrderAsync pre-checks it, then
        // another actor's request-bill COMMITS while placement is running
        // (staged here through the validator hook, which CreateOrderAsync
        // invokes mid-placement, after the pre-check and before the insert).
        // The in-transaction revalidation inside CreateOrderAsync must reject
        // with orders.session_not_open and create NO order. Without the
        // backstop this placement succeeds, so the test pins the fix, not
        // the pre-check (which saw Open and passed).
        var s = Build();
        var session = await OpenAsync(s);
        _validator.OnValidate = () =>
        {
            var row = _db.TableSessions.IgnoreQueryFilters().First(x => x.Id == session.Id);
            row.Status = TableSessionStatus.BillRequested;
            _db.SaveChanges();
            _db.ChangeTracker.Clear();
        };
        var add = await s.Service.AddSessionOrderAsync(session.Id, SessionOrder(s, "race-1"));
        Assert.False(add.IsSuccess);
        Assert.Equal("orders.session_not_open", add.Failure!.Code);
        Assert.Equal(409, add.Failure.HttpStatus);
        // No order was created — neither on the session nor under the key.
        var orders = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TableSessionId == session.Id).ToListAsync();
        Assert.Empty(orders);
        var detail = await s.Service.GetTableSessionAsync(session.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        Assert.Empty(detail.Value!.Bill.Orders);
    }

    [Fact]
    public async Task Cancel_WithLiveOrders_IsNotSettled_EmptySessionCancels()
    {
        var s = Build();
        var session = await OpenAsync(s);
        await AddAsync(s, session.Id, "cancel-1");
        var blocked = await s.Service.CancelTableSessionAsync(session.Id,
            new CancelTableSessionRequest("Party left"));
        Assert.False(blocked.IsSuccess);
        Assert.Equal("orders.session_not_settled", blocked.Failure!.Code);

        var empty = await OpenAsync(s, Guid.NewGuid());
        var noReason = await s.Service.CancelTableSessionAsync(empty.Id, new CancelTableSessionRequest(" "));
        Assert.False(noReason.IsSuccess);
        Assert.Equal("orders.validation", noReason.Failure!.Code);
        var cancelled = await s.Service.CancelTableSessionAsync(empty.Id,
            new CancelTableSessionRequest("Opened by mistake"));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Code);
        Assert.Equal(TableSessionStatus.Cancelled, cancelled.Value!.Status);
    }

    [Fact]
    public async Task ForeignSession_IsNotFoundOnEveryOperation()
    {
        var s = Build();
        var session = await OpenAsync(s);
        // A second tenant's context: the same session id must be invisible.
        var otherTenant = Guid.NewGuid();
        using (_tenant.Change(otherTenant))
        {
            var get = await s.Service.GetTableSessionAsync(session.Id);
            Assert.False(get.IsSuccess);
            Assert.Equal("orders.not_found", get.Failure!.Code);
            var add = await s.Service.AddSessionOrderAsync(session.Id, SessionOrder(s, "foreign-1"));
            Assert.False(add.IsSuccess);
            Assert.Equal("orders.not_found", add.Failure!.Code);
            var close = await s.Service.CloseTableSessionAsync(session.Id, new CloseTableSessionRequest());
            Assert.False(close.IsSuccess);
            Assert.Equal("orders.not_found", close.Failure!.Code);
            var list = await s.Service.ListTableSessionsAsync(s.BranchId, null, 1, 20);
            Assert.Equal(0, list.TotalCount);
        }
    }

    [Fact]
    public async Task SessionOrderWithoutAnyPhone_IsAccepted_E02()
    {
        // E-02: the table is the identity — a session order needs no
        // guest name/mobile from session or request.
        var s = Build();
        var opened = await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, _tableId));
        Assert.True(opened.IsSuccess, opened.Failure?.Code);
        var add = await s.Service.AddSessionOrderAsync(opened.Value!.Id, SessionOrder(s, "phone-1"));
        Assert.True(add.IsSuccess, add.Failure?.Code);
        Assert.Equal("Table guest", add.Value!.CustomerName);
        Assert.Equal(string.Empty, add.Value.CustomerPhone);
    }

    [Fact]
    public async Task GenericStaffCreate_CannotMintADineInOrder()
    {
        var s = Build();
        var result = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "generic-dinein", orderType: OrderType.DineIn));
        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
    }
}
