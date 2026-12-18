using CoreKit.Catalog.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// E-08 guest running bill: itemized per round (lines as sold, deal
/// composition, tax/discount/service, paid/outstanding per round and in
/// total), multiple orders in one sitting, and a read-only FINAL bill
/// that survives staff close/cancel for a bounded window — only for the
/// table token's own table, and only while that sitting is the table's
/// most recent (the next party never reads the previous party's bill
/// through the shared printed QR). No guest settle/close exists; staff
/// settlement (B7) is untouched. Same harness shape as
/// OrdersDineInRound4Tests.
/// </summary>
public sealed class OrdersGuestBillE08Tests : IDisposable
{
    private const string Token = "table-token-e08";
    private const string OtherTableToken = "table-token-e08-other";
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
    private readonly FakeBranchOrderingSettingsReader _settings = new();
    private readonly FakeOrdersStaffMembershipChecker _membership = new();
    private readonly FakeTableContextResolver _tableContexts = new();
    private readonly Guid _tableId = Guid.NewGuid();
    private readonly Guid _otherTableId = Guid.NewGuid();

    public OrdersGuestBillE08Tests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings, _membership, _tableContexts);

    private void RegisterTokens(OrdersScenario s)
    {
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);
        _tableContexts.AddTable(OtherTableToken, s.TenantId, s.StoreId, s.BranchId, _otherTableId);
    }

    private async Task<TableSessionDto> OpenAsync(OrdersScenario s)
    {
        var result = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Family", CustomerPhone: "03001234567"));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    private static CreateSessionOrderRequest BurgerOrder(OrdersScenario s, string key,
        int quantity = 1, OrderDiscountType discount = OrderDiscountType.None,
        decimal? discountValue = null, string? discountReason = null)
        => new(
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, quantity) },
            IdempotencyKey: OrdersSeed.PadKey(key),
            DiscountType: discount, DiscountValue: discountValue, DiscountReason: discountReason);

    private async Task<OrderDetailDto> AddAsync(OrdersScenario s, Guid sessionId, CreateSessionOrderRequest request)
    {
        var result = await s.Service.AddSessionOrderAsync(sessionId, request);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    private async Task<PublicTableSessionBillDto> BillAsync(OrdersScenario s, string token = Token)
    {
        var bill = await s.Service.GetPublicTableSessionBillAsync(new PublicTableBillRequest(token));
        Assert.True(bill.IsSuccess, bill.Failure?.Code);
        return bill.Value!;
    }

    private static async Task<OrderDetailDto> TransitionAsync(OrdersScenario s, OrderDetailDto order,
        OrderStatus target, string? reason = null)
    {
        var result = await s.Service.TransitionAsync(order.Id,
            new OrderTransitionRequest(TargetStatus: target, Reason: reason, ExpectedConcurrencyStamp: order.ConcurrencyStamp));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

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

    private static async Task PayAsync(OrdersScenario s, OrderDetailDto order, decimal amount, string key)
    {
        var result = await s.Service.RecordPaymentAsync(order.Id,
            new RecordOrderPaymentRequest(amount, OrderPaymentMethod.Cash, key));
        Assert.True(result.IsSuccess, result.Failure?.Code);
    }

    [Fact]
    public async Task Bill_IsItemizedPerRound_WithDealComponentsAndAuthoritativeTotals()
    {
        _settings.TaxRatePercent = 10m;
        _settings.ServiceChargeRatePercent = 5m;
        var s = Build();
        RegisterTokens(s);
        var session = await OpenAsync(s);

        // Round 1: 2 burgers at 500, 10% staff discount → subtotal 1000,
        // discount 100, tax 90 (10% of 900), service 45 (5% of 900),
        // total 1035, paid in full at the counter (the product records
        // no partial payments) → nothing still to pay on this round.
        var first = await AddAsync(s, session.Id, BurgerOrder(s, "e08-1", quantity: 2,
            OrderDiscountType.Percent, 10m, "Family regulars"));
        await PayAsync(s, first, 1035m, "e08-1-pay");

        // Round 2: a deal line at 810 with frozen composition → tax 81,
        // service 40.50, total 931.50.
        _menuReader.AddItem(s.FriesItemId, "Family Deal");
        _validator.UnitPrices[s.FriesItemId] = 810m;
        _validator.DealComponents[s.FriesItemId] = new[]
        {
            new CatalogDealComponentSnapshotDto("Family Burger", 2),
            new CatalogDealComponentSnapshotDto("Family Drink", 2),
        };
        await AddAsync(s, session.Id, new CreateSessionOrderRequest(
            Lines: new[] { new OrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 1) },
            IdempotencyKey: OrdersSeed.PadKey("e08-2")));

        var bill = await BillAsync(s);
        Assert.Equal(TableSessionStatus.Open, bill.Status);
        Assert.False(bill.IsFinal);
        Assert.Equal("PKR", bill.Currency);
        Assert.Equal(2, bill.Orders.Count);
        // Backend-authoritative sums over the frozen snapshots.
        Assert.Equal(1810m, bill.Subtotal);
        Assert.Equal(100m, bill.DiscountAmount);
        Assert.Equal(171m, bill.TaxAmount);
        Assert.Equal(85.50m, bill.ServiceChargeAmount);
        Assert.Equal(1966.50m, bill.Total);
        Assert.Equal(1035m, bill.AmountPaid);
        Assert.Equal(931.50m, bill.OutstandingAmount);
        Assert.Equal(bill.Total,
            (bill.Subtotal - bill.DiscountAmount) + bill.TaxAmount
            + bill.ServiceChargeAmount + bill.DeliveryCharge);

        var round1 = bill.Orders[0];
        Assert.Equal(first.OrderNumber, round1.OrderNumber);
        Assert.NotNull(round1.CreatedAtUtc);
        Assert.Equal(100m, round1.DiscountAmount);
        Assert.Equal(90m, round1.TaxAmount);
        Assert.Equal(45m, round1.ServiceChargeAmount);
        Assert.Equal(1035m, round1.Total);
        Assert.Equal(1035m, round1.AmountPaid);
        Assert.Equal(0m, round1.OutstandingAmount);
        var burger = Assert.Single(round1.Items!);
        Assert.Equal(2, burger.Quantity);
        Assert.Equal(500m, burger.UnitPrice);
        Assert.Equal(1000m, burger.LineTotal);
        Assert.False(burger.IsDeal);
        Assert.Single(burger.Modifiers);

        var round2 = bill.Orders[1];
        Assert.Equal(931.50m, round2.Total);
        Assert.Equal(931.50m, round2.OutstandingAmount);
        var deal = Assert.Single(round2.Items!);
        Assert.Equal("Family Deal", deal.ProductName);
        Assert.True(deal.IsDeal);
        Assert.Equal(810m, deal.UnitPrice);
        Assert.Equal(2, deal.Components!.Count);
        Assert.Contains(deal.Components, c => c.Name == "Family Burger" && c.Quantity == 2);
        Assert.Contains(deal.Components, c => c.Name == "Family Drink" && c.Quantity == 2);

        // Bill-requested is still the live running bill, not final.
        var billed = await s.Service.RequestSessionBillAsync(session.Id);
        Assert.True(billed.IsSuccess, billed.Failure?.Code);
        var afterAsk = await BillAsync(s);
        Assert.Equal(TableSessionStatus.BillRequested, afterAsk.Status);
        Assert.False(afterAsk.IsFinal);
        Assert.Equal(1966.50m, afterAsk.Total);
    }

    [Fact]
    public async Task FinalBill_SurvivesClose_ForABoundedWindow_ThenCollapses()
    {
        var s = Build();
        RegisterTokens(s);
        var session = await OpenAsync(s);
        var order = await AddAsync(s, session.Id, BurgerOrder(s, "e08-close-1"));
        order = await CompleteAsync(s, order);
        await PayAsync(s, order, order.Total, "e08-close-1-pay");
        var closed = await s.Service.CloseTableSessionAsync(session.Id, new CloseTableSessionRequest());
        Assert.True(closed.IsSuccess, closed.Failure?.Code);

        // The guest still sees the final bill: items, paid state, zero due.
        var final = await BillAsync(s);
        Assert.Equal(TableSessionStatus.Closed, final.Status);
        Assert.True(final.IsFinal);
        Assert.NotNull(final.ClosedAtUtc);
        Assert.Equal(order.Total, final.Total);
        Assert.Equal(order.Total, final.AmountPaid);
        Assert.Equal(0m, final.OutstandingAmount);
        var round = Assert.Single(final.Orders);
        Assert.Equal(OrderStatus.Completed, round.Status);
        Assert.Equal(0m, round.OutstandingAmount);
        Assert.Single(round.Items!);

        // Inside the window it still answers; past it, the identical
        // oracle-free not-found as a bad token.
        _time.Now = _time.Now.AddHours(3);
        Assert.True((await BillAsync(s)).IsFinal);
        _time.Now = _time.Now.AddHours(2);
        var gone = await s.Service.GetPublicTableSessionBillAsync(new PublicTableBillRequest(Token));
        Assert.False(gone.IsSuccess);
        Assert.Equal("orders.not_found", gone.Failure!.Code);
        Assert.Equal(404, gone.Failure.HttpStatus);
    }

    [Fact]
    public async Task FinalBill_UntouchedPastExpiryPlusWindow_CollapsesOnFirstTouch()
    {
        // Lazy expiry must not restart the final-bill window: the
        // window measures from ExpiresAtUtc (when the sitting ended),
        // not from the touch that finally auto-cancels it. Nobody
        // touches this sitting until after ExpiresAtUtc + 4 h, so the
        // very first bill read already collapses to orders.not_found.
        _settings.TableSessionLifetimeHours = 1;
        var s = Build();
        RegisterTokens(s);
        var session = await OpenAsync(s);
        Assert.NotNull(session.ExpiresAtUtc);
        // Q-06: settled sitting (completed + paid, never closed) —
        // expiry auto-cancels it; a live/unpaid sitting would move
        // to BillRequested instead (pinned in OrdersQ05Q06Tests).
        var settled = await AddAsync(s, session.Id, BurgerOrder(s, "e08-expiry-1"));
        settled = await CompleteAsync(s, settled);
        await PayAsync(s, settled, settled.Total, "e08-expiry-1-pay");

        _time.Now = new DateTimeOffset(
            session.ExpiresAtUtc!.Value.AddHours(4).AddMinutes(1), TimeSpan.Zero);
        var gone = await s.Service.GetPublicTableSessionBillAsync(new PublicTableBillRequest(Token));
        Assert.False(gone.IsSuccess);
        Assert.Equal("orders.not_found", gone.Failure!.Code);
        Assert.Equal(404, gone.Failure.HttpStatus);

        // The touch did expire the sitting, stamping the end instant
        // (ExpiresAtUtc) as ClosedAtUtc; UpdatedAtUtc alone carries
        // the touch time and must not drive the window.
        var row = await _db.TableSessions.IgnoreQueryFilters().AsNoTracking()
            .FirstAsync(x => x.Id == session.Id);
        Assert.Equal(TableSessionStatus.Cancelled, row.Status);
        Assert.Equal("Session expired.", row.CancelReason);
        Assert.Equal(session.ExpiresAtUtc, row.ClosedAtUtc);
        Assert.Equal(_time.Now.UtcDateTime, row.UpdatedAtUtc);
    }

    [Fact]
    public async Task FinalBill_NewerSittingReplacesIt_AndOtherTablesTokenSeesNothing()
    {
        var s = Build();
        RegisterTokens(s);
        var session = await OpenAsync(s);
        var order = await AddAsync(s, session.Id, BurgerOrder(s, "e08-next-1"));
        order = await CompleteAsync(s, order);
        await PayAsync(s, order, order.Total, "e08-next-1-pay");
        var closed = await s.Service.CloseTableSessionAsync(session.Id, new CloseTableSessionRequest());
        Assert.True(closed.IsSuccess, closed.Failure?.Code);
        Assert.True((await BillAsync(s)).IsFinal);

        // Another table's token never reaches this table's bill (S-03).
        var other = await s.Service.GetPublicTableSessionBillAsync(new PublicTableBillRequest(OtherTableToken));
        Assert.False(other.IsSuccess);
        Assert.Equal("orders.not_found", other.Failure!.Code);

        // The next party's sitting replaces the final bill at once —
        // the shared printed QR must not leak the previous bill.
        await OpenAsync(s);
        var next = await BillAsync(s);
        Assert.Equal(TableSessionStatus.Open, next.Status);
        Assert.False(next.IsFinal);
        Assert.Empty(next.Orders);
        Assert.Equal(0m, next.Total);
    }

    [Fact]
    public async Task FinalBill_CancelledSittingListsDeadRoundsExcludedFromTotals()
    {
        var s = Build();
        RegisterTokens(s);
        var session = await OpenAsync(s);
        var order = await AddAsync(s, session.Id, BurgerOrder(s, "e08-cancel-1"));
        await TransitionAsync(s, order, OrderStatus.Cancelled, "Guest left");
        var cancelled = await s.Service.CancelTableSessionAsync(session.Id,
            new CancelTableSessionRequest("Party left"));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Code);

        var final = await BillAsync(s);
        Assert.Equal(TableSessionStatus.Cancelled, final.Status);
        Assert.True(final.IsFinal);
        Assert.Equal(0m, final.Total);
        Assert.Equal(0m, final.OutstandingAmount);
        var round = Assert.Single(final.Orders);
        Assert.Equal(OrderStatus.Cancelled, round.Status);
        Assert.Equal(0m, round.OutstandingAmount);
        Assert.Single(round.Items!);
    }
}
