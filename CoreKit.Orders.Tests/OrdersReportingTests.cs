using CoreKit.Identity.Contracts;
using CoreKit.Delivery.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Reporting (A-04, D-130 — PRD §12): the five grouped reads beside the
/// existing summary. Every measure reuses the summary's definitions
/// (Completed-only sales; collected = AmountPaid − AmountRefunded over
/// live orders), payment-method totals bucket by the day the money
/// MOVED, top products rank the Completed set's item snapshots
/// (MVP-14: pending/confirmed items are not sales yet), and staff
/// activity reads the already-recorded actor facts. All scenarios are
/// driven through the real creation / transition / payment surfaces
/// with the scenario clock moved between days — never seeded rows.
/// </summary>
public sealed class OrdersReportingTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero) };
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

    private static readonly DateTime From = new(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2026, 12, 8, 23, 59, 59, DateTimeKind.Utc);

    public OrdersReportingTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings, _membership);

    private void SetDay(int day) =>
        _time.Now = new DateTimeOffset(2026, 12, day, 10, 0, 0, TimeSpan.Zero);

    private static CreateStaffOrderRequest Lines(OrdersScenario s, string key, params OrderLineRequest[] lines)
        => OrdersSeed.StaffRequest(s, key) with { Lines = lines };

    private async Task PayAsync(OrdersScenario s, OrderDetailDto order, OrderPaymentMethod method, string key)
    {
        var paid = await s.Service.RecordPaymentAsync(order.Id,
            new RecordOrderPaymentRequest(order.Total, method, key));
        Assert.True(paid.IsSuccess, paid.Failure?.Code);
    }

    /// <summary>Drive a placed order to Completed through the real
    /// transitions (Confirmed → Preparing → Ready → handed over →
    /// Completed), the state MVP-14 top-products counts as sold.</summary>
    private static async Task CompleteAsync(OrdersScenario s, OrderDetailDto order)
    {
        var confirmed = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed);
        var preparing = await OrdersSeed.TransitionAsync(s, confirmed, OrderStatus.Preparing);
        var ready = await OrdersSeed.TransitionAsync(s, preparing, OrderStatus.Ready);
        var handed = await s.Service.AdvanceFulfillmentAsync(ready.Id,
            new AdvanceFulfillmentRequest(TargetStatus: FulfillmentStatus.HandedOver,
                ExpectedConcurrencyStamp: ready.ConcurrencyStamp));
        Assert.True(handed.IsSuccess, handed.Failure?.Code);
        await OrdersSeed.TransitionAsync(s, handed.Value!, OrderStatus.Completed);
    }

    // -- Daily series ----------------------------------------------------

    [Fact]
    public async Task The_daily_series_groups_orders_by_shop_local_day()
    {
        var s = Build();
        SetDay(6);
        await OrdersSeed.CreatePendingAsync(s, "day-6");
        SetDay(7);
        await OrdersSeed.CreateCompletedAsync(s, "day-7");
        SetDay(8);
        var day8 = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "day-8", quantity: 1));
        Assert.True(day8.IsSuccess, day8.Failure?.Code);

        var result = await s.Service.GetDailySalesAsync(From, To);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var rows = result.Value!;
        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { new DateOnly(2026, 12, 6), new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 8) },
            rows.Select(r => r.Date).ToArray());
        Assert.All(rows, r => Assert.Equal(1, r.TotalOrders));
        // Only day 7 has a sale (Completed-only); the completed order is
        // unpaid, so its 1000 sits in day 7's outstanding, not collected.
        Assert.Equal(0m, rows[0].SalesTotal);
        Assert.Equal(1000m, rows[1].SalesTotal);
        Assert.Equal(1, rows[1].CompletedOrders);
        Assert.Equal(0m, rows[2].SalesTotal);
        Assert.Equal(1000m, rows[0].OutstandingAmount);
        Assert.Equal(1000m, rows[1].OutstandingAmount);
        Assert.Equal(500m, rows[2].OutstandingAmount);
        Assert.All(rows, r => Assert.Equal("PKR", r.Currency));
    }

    [Fact]
    public async Task The_daily_series_reconciles_with_the_range_summary()
    {
        var s = Build();
        SetDay(7);
        var completed = await OrdersSeed.CreateCompletedAsync(s, "rec-a");
        await PayAsync(s, completed, OrderPaymentMethod.Cash, "rec-a-pay");
        var confirmed = await OrdersSeed.CreateConfirmedAsync(s, "rec-b");
        Assert.Equal(1000m, confirmed.Total);
        var cancelled = await OrdersSeed.CreatePendingAsync(s, "rec-c");
        await OrdersSeed.TransitionAsync(s, cancelled, OrderStatus.Cancelled);

        var daily = await s.Service.GetDailySalesAsync(From, To);
        Assert.True(daily.IsSuccess, daily.Failure?.Code);
        var summary = await s.Service.GetOrderSummaryAsync(From, To);
        Assert.True(summary.IsSuccess, summary.Failure?.Code);

        var dailyRows = daily.Value!;
        Assert.Equal(summary.Value!.TotalOrders, dailyRows.Sum(r => r.TotalOrders));
        Assert.Equal(summary.Value.SalesTotal, dailyRows.Sum(r => r.SalesTotal));
        Assert.Equal(summary.Value.CollectedAmount, dailyRows.Sum(r => r.CollectedAmount));
        Assert.Equal(summary.Value.OutstandingAmount, dailyRows.Sum(r => r.OutstandingAmount));
    }

    [Fact]
    public async Task The_daily_series_counts_dead_orders_in_totals_only()
    {
        var s = Build();
        SetDay(7);
        var cancelled = await OrdersSeed.CreatePendingAsync(s, "dead-a");
        await OrdersSeed.TransitionAsync(s, cancelled, OrderStatus.Cancelled);
        var rejected = await OrdersSeed.CreatePendingAsync(s, "dead-b");
        await OrdersSeed.TransitionAsync(s, rejected, OrderStatus.Rejected, reason: "No stock");

        var result = await s.Service.GetDailySalesAsync(From, To);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var row = Assert.Single(result.Value!);
        Assert.Equal(2, row.TotalOrders);
        Assert.Equal(0, row.CompletedOrders);
        Assert.Equal(0m, row.SalesTotal);
        Assert.Equal(0m, row.CollectedAmount);
        Assert.Equal(0m, row.OutstandingAmount);
    }

    // -- Branch comparison -------------------------------------------------

    [Fact]
    public async Task The_branch_comparison_reports_each_branchs_figures()
    {
        var s = Build();
        var east = _stores.AddBranch(s.TenantId, s.StoreId, "east", "East Branch");
        SetDay(7);
        await OrdersSeed.CreateCompletedAsync(s, "br-main");
        var eastOrder = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "br-east", quantity: 1) with { BranchId = east.BranchId });
        Assert.True(eastOrder.IsSuccess, eastOrder.Failure?.Code);

        var result = await s.Service.GetBranchComparisonAsync(From, To);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var rows = result.Value!;
        Assert.Equal(2, rows.Count);
        var main = Assert.Single(rows, r => r.BranchId == s.BranchId);
        Assert.Equal(1, main.TotalOrders);
        Assert.Equal(1, main.CountByStatus[OrderStatus.Completed]);
        Assert.Equal(1000m, main.SalesTotal);
        var eastRow = Assert.Single(rows, r => r.BranchId == east.BranchId);
        Assert.Equal(1, eastRow.TotalOrders);
        Assert.Equal(1, eastRow.CountByStatus[OrderStatus.PendingConfirmation]);
        Assert.Equal(0m, eastRow.SalesTotal);
        Assert.Equal(500m, eastRow.OutstandingAmount);
        // D-146C: branch names ride the DTO, resolved through Store's contract.
        Assert.Equal("Main Branch", main.BranchName);
        Assert.Equal("East Branch", eastRow.BranchName);
    }

    [Fact]
    public async Task The_daily_series_buckets_by_pakistan_day_not_utc_day()
    {
        // D-146C: 2026-12-06 20:30 UTC is 2026-12-07 01:30 in Pakistan —
        // the order belongs to the 7th's trading day, not the 6th's.
        var s = Build();
        _time.Now = new DateTimeOffset(2026, 12, 6, 20, 30, 0, TimeSpan.Zero);
        await OrdersSeed.CreatePendingAsync(s, "pkt-late");
        _time.Now = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        await OrdersSeed.CreatePendingAsync(s, "pkt-next");

        var result = await s.Service.GetDailySalesAsync(From, To);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var row = Assert.Single(result.Value!);
        Assert.Equal(new DateOnly(2026, 12, 7), row.Date);
        Assert.Equal(2, row.TotalOrders);
    }

    // -- Payment-method totals ----------------------------------------------

    [Fact]
    public async Task Payment_method_totals_group_collections_and_refunds_by_method()
    {
        var s = Build();
        SetDay(7);
        var cash = await OrdersSeed.CreatePendingAsync(s, "pm-cash");
        await PayAsync(s, cash, OrderPaymentMethod.Cash, "pm-cash-pay");
        var bank = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "pm-bank", quantity: 1));
        Assert.True(bank.IsSuccess, bank.Failure?.Code);
        // D-149: bank-transfer recording is refused for new payments; a
        // historical row (seeded directly, as pre-D-149 data would exist)
        // must still group in reporting.
        var refused = await s.Service.RecordPaymentAsync(bank.Value!.Id,
            new RecordOrderPaymentRequest(bank.Value.Total, OrderPaymentMethod.BankTransferManual, "pm-bank-pay"));
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.payment_method_not_eligible", refused.Failure!.Code);
        _db.OrderPayments.Add(new OrderPayment
        {
            Id = Guid.NewGuid(), OrderId = bank.Value.Id,
            Method = OrderPaymentMethod.BankTransferManual, Amount = bank.Value.Total,
            Status = PaymentStatus.Paid, RecordedByUserId = _actor,
            IdempotencyKey = "pm-bank-historical", CreatedAtUtc = _time.Now.UtcDateTime
        });
        await _db.SaveChangesAsync();
        var refunded = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "pm-ref", quantity: 1));
        Assert.True(refunded.IsSuccess, refunded.Failure?.Code);
        await PayAsync(s, refunded.Value!, OrderPaymentMethod.Cash, "pm-ref-pay");
        var refund = await s.Service.RefundPaymentAsync(refunded.Value!.Id,
            new RefundOrderPaymentRequest(refunded.Value.Total, OrderPaymentMethod.Cash, "pm-ref-refund"));
        Assert.True(refund.IsSuccess, refund.Failure?.Code);

        var result = await s.Service.GetPaymentMethodTotalsAsync(From, To);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var rows = result.Value!;
        Assert.Equal(2, rows.Count);
        var cashRow = Assert.Single(rows, r => r.Method == OrderPaymentMethod.Cash);
        Assert.Equal(1500m, cashRow.CollectedAmount);
        Assert.Equal(500m, cashRow.RefundedAmount);
        Assert.Equal(1000m, cashRow.NetAmount);
        var bankRow = Assert.Single(rows, r => r.Method == OrderPaymentMethod.BankTransferManual);
        Assert.Equal(500m, bankRow.CollectedAmount);
        Assert.Equal(0m, bankRow.RefundedAmount);
        Assert.Equal(500m, bankRow.NetAmount);
    }

    [Fact]
    public async Task Payment_method_totals_use_the_payment_date_not_the_order_date()
    {
        var s = Build();
        SetDay(6);
        var order = await OrdersSeed.CreatePendingAsync(s, "pm-date");
        SetDay(7);
        await PayAsync(s, order, OrderPaymentMethod.Cash, "pm-date-pay");

        // The money moved on day 7: a day-7 report sees it...
        var day7 = await s.Service.GetPaymentMethodTotalsAsync(
            new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 7, 23, 59, 59, DateTimeKind.Utc));
        Assert.True(day7.IsSuccess, day7.Failure?.Code);
        Assert.Equal(1000m, Assert.Single(day7.Value!, r => r.Method == OrderPaymentMethod.Cash).CollectedAmount);

        // ...a day-6 report does not — but still returns both methods,
        // zero-filled.
        var day6 = await s.Service.GetPaymentMethodTotalsAsync(
            new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 6, 23, 59, 59, DateTimeKind.Utc));
        Assert.True(day6.IsSuccess, day6.Failure?.Code);
        Assert.Equal(2, day6.Value!.Count);
        Assert.All(day6.Value, r => Assert.Equal(0m, r.NetAmount));
    }

    [Fact]
    public async Task Payment_method_totals_honour_the_branch_filter_via_the_parent_order()
    {
        var s = Build();
        var east = _stores.AddBranch(s.TenantId, s.StoreId, "east", "East Branch");
        SetDay(7);
        var main = await OrdersSeed.CreatePendingAsync(s, "pm-br-main");
        await PayAsync(s, main, OrderPaymentMethod.Cash, "pm-br-main-pay");
        var eastOrder = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "pm-br-east", quantity: 1) with { BranchId = east.BranchId });
        Assert.True(eastOrder.IsSuccess, eastOrder.Failure?.Code);
        await PayAsync(s, eastOrder.Value!, OrderPaymentMethod.Cash, "pm-br-east-pay");

        var eastOnly = await s.Service.GetPaymentMethodTotalsAsync(From, To, east.BranchId);
        Assert.True(eastOnly.IsSuccess, eastOnly.Failure?.Code);
        Assert.Equal(500m, Assert.Single(eastOnly.Value!, r => r.Method == OrderPaymentMethod.Cash).CollectedAmount);

        var all = await s.Service.GetPaymentMethodTotalsAsync(From, To);
        Assert.True(all.IsSuccess, all.Failure?.Code);
        Assert.Equal(1500m, Assert.Single(all.Value!, r => r.Method == OrderPaymentMethod.Cash).CollectedAmount);
    }

    // -- Top products ---------------------------------------------------------

    [Fact]
    public async Task Top_products_rank_by_quantity_over_completed_orders_only()
    {
        var s = Build();
        _validator.UnitPrices[s.FriesItemId] = 100m;
        SetDay(7);
        var first = await s.Service.CreateStaffOrderAsync(Lines(s, "tp-1",
            new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId, s.ColaId }, 2),
            new OrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 2)));
        Assert.True(first.IsSuccess, first.Failure?.Code);
        var second = await s.Service.CreateStaffOrderAsync(Lines(s, "tp-2",
            new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId, s.ColaId }, 3)));
        Assert.True(second.IsSuccess, second.Failure?.Code);
        var third = await s.Service.CreateStaffOrderAsync(Lines(s, "tp-3",
            new OrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 5)));
        Assert.True(third.IsSuccess, third.Failure?.Code);
        await CompleteAsync(s, first.Value!);
        await CompleteAsync(s, second.Value!);
        await CompleteAsync(s, third.Value!);
        // A still-pending order is not a sale yet (MVP-14): its 10 fries
        // must not appear either.
        var pending = await s.Service.CreateStaffOrderAsync(Lines(s, "tp-pending",
            new OrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 10)));
        Assert.True(pending.IsSuccess, pending.Failure?.Code);
        // A cancelled order's items were never sold: its 10 burgers must
        // not appear anywhere in the ranking.
        var cancelled = await s.Service.CreateStaffOrderAsync(Lines(s, "tp-dead",
            new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId, s.ColaId }, 10)));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Code);
        await OrdersSeed.TransitionAsync(s, cancelled.Value!, OrderStatus.Cancelled);

        var result = await s.Service.GetTopProductsAsync(From, To);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var rows = result.Value!;
        Assert.Equal(2, rows.Count);
        // Fries win on quantity (7 vs 5) despite lower revenue.
        Assert.Equal(s.FriesItemId, rows[0].MenuItemId);
        Assert.Equal(7, rows[0].QuantitySold);
        Assert.Equal(700m, rows[0].Revenue);
        Assert.Equal(2, rows[0].OrderCount);
        Assert.Equal(s.BurgerItemId, rows[1].MenuItemId);
        Assert.Equal(5, rows[1].QuantitySold);
        Assert.Equal(2500m, rows[1].Revenue);
        Assert.Equal(2, rows[1].OrderCount);
        Assert.Equal("Large", rows[1].VariantName);
    }

    [Fact]
    public async Task Top_products_break_ties_by_revenue_then_name()
    {
        var s = Build();
        SetDay(7);
        // Equal quantities (2 each): the burger's higher revenue ranks it
        // first.
        _validator.UnitPrices[s.FriesItemId] = 100m;
        var mixed = await s.Service.CreateStaffOrderAsync(Lines(s, "tp-tie-1",
            new OrderLineRequest(s.BurgerItemId, null, Array.Empty<Guid>(), 2),
            new OrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 2)));
        Assert.True(mixed.IsSuccess, mixed.Failure?.Code);
        await CompleteAsync(s, mixed.Value!);
        var byRevenue = await s.Service.GetTopProductsAsync(From, To);
        Assert.True(byRevenue.IsSuccess, byRevenue.Failure?.Code);
        Assert.Equal(s.BurgerItemId, byRevenue.Value![0].MenuItemId);
        Assert.Equal(s.FriesItemId, byRevenue.Value[1].MenuItemId);
    }

    [Fact]
    public async Task Top_products_limit_is_clamped()
    {
        var s = Build();
        SetDay(7);
        var order = await s.Service.CreateStaffOrderAsync(Lines(s, "tp-clamp",
            new OrderLineRequest(s.BurgerItemId, null, Array.Empty<Guid>(), 1),
            new OrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 1)));
        Assert.True(order.IsSuccess, order.Failure?.Code);
        await CompleteAsync(s, order.Value!);

        // 0 clamps up to 1; an oversized limit clamps to the [1, 50]
        // band and simply returns everything there is.
        var clampedLow = await s.Service.GetTopProductsAsync(From, To, null, 0);
        Assert.True(clampedLow.IsSuccess, clampedLow.Failure?.Code);
        Assert.Single(clampedLow.Value!);
        var clampedHigh = await s.Service.GetTopProductsAsync(From, To, null, 999);
        Assert.True(clampedHigh.IsSuccess, clampedHigh.Failure?.Code);
        Assert.Equal(2, clampedHigh.Value!.Count);
    }

    // -- Staff activity -------------------------------------------------------

    [Fact]
    public async Task Staff_activity_reports_each_actor_separately()
    {
        var s = Build();
        SetDay(7);
        await OrdersSeed.CreatePendingAsync(s, "act-a1");
        var completed = await OrdersSeed.CreateCompletedAsync(s, "act-a2");
        await PayAsync(s, completed, OrderPaymentMethod.Cash, "act-a2-pay");

        // A second staff member on the same tenant, through a second
        // service instance carrying their actor id.
        var actor2 = Guid.NewGuid();
        var service2 = OrdersSeed.Service(_db, _tenant, _time, actor2, _stores, _lookup,
            _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings);
        var other = await service2.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "act-b1"));
        Assert.True(other.IsSuccess, other.Failure?.Code);

        var result = await s.Service.GetStaffActivityAsync(From, To);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var rows = result.Value!;
        Assert.Equal(2, rows.Count);
        var mine = Assert.Single(rows, r => r.UserId == _actor);
        Assert.Equal(2, mine.OrdersCreated);
        Assert.Equal(1, mine.OrdersCompleted);
        Assert.Equal(1, mine.PaymentsRecorded);
        Assert.Equal(1000m, mine.PaymentsCollectedAmount);
        Assert.Equal(0m, mine.RefundsRecordedAmount);
        var theirs = Assert.Single(rows, r => r.UserId == actor2);
        Assert.Equal(1, theirs.OrdersCreated);
        Assert.Equal(0, theirs.OrdersCompleted);
        Assert.Equal(0, theirs.PaymentsRecorded);
    }

    [Fact]
    public async Task Staff_activity_ignores_a_fulfillment_row_whose_to_status_is_completed()
    {
        // R3 pre-step L2 — the pin for the completion query's
        // Kind == OrderHistoryKind.Status leg (OrderService.Reporting.cs):
        // fulfillment rows carry the order's UNCHANGED status as ToStatus,
        // so without the Kind leg a fulfillment row recorded while the
        // order's status is Completed would be counted as a completion.
        // No landed service path writes such a row today
        // (AdvanceFulfillmentAsync advances only from Ready), so the row
        // is written directly — in exactly the field shape that
        // operation's fulfillment-audit block produces (Kind =
        // Fulfillment, FromStatus = ToStatus = the order's status at the
        // move, the fulfillment legs beside them, a Staff actor) — for a
        // SECOND actor, on an order the first actor genuinely completed.
        var s = Build();
        SetDay(7);
        var completed = await OrdersSeed.CreateCompletedAsync(s, "act-kind");

        var actor2 = Guid.NewGuid();
        _db.OrderStatusHistory.Add(new OrderStatusHistory
        {
            Id = Guid.NewGuid(),
            OrderId = completed.Id,
            Kind = OrderHistoryKind.Fulfillment,
            FromStatus = OrderStatus.Completed,
            ToStatus = OrderStatus.Completed,
            FromFulfillmentStatus = FulfillmentStatus.HandedOver,
            ToFulfillmentStatus = FulfillmentStatus.HandedOver,
            ActorUserId = actor2,
            ActorKind = OrderActorKind.Staff,
            Reason = null,
            CreatedAtUtc = _time.Now.UtcDateTime,
        });
        await _db.SaveChangesAsync();

        var result = await s.Service.GetStaffActivityAsync(From, To);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        // The genuine Status-row completion still counts for its actor…
        Assert.Equal(1, Assert.Single(result.Value!, r => r.UserId == _actor).OrdersCompleted);
        // …and the fulfillment row counts for NOBODY: actor2 has no
        // completion (and, having no other recorded activity, may have
        // no row at all). If the Kind leg were removed, actor2 would
        // appear here with OrdersCompleted == 1 and this test would fail.
        var theirs = result.Value!.SingleOrDefault(r => r.UserId == actor2);
        Assert.True(theirs is null || theirs.OrdersCompleted == 0,
            "A Fulfillment-kind history row must never count as a completion.");
    }

    [Fact]
    public async Task Staff_activity_counts_rider_assignments_and_waiter_sessions()
    {
        var s = Build();
        SetDay(7);
        var rider = Guid.NewGuid();
        _membership.AddMember(s.TenantId, rider);
        var delivery = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "act-del", orderType: OrderType.Delivery) with
            { DeliveryAddress = "House 1, Street 2" });
        Assert.True(delivery.IsSuccess, delivery.Failure?.Code);
        var assigned = await s.Delivery.AssignRiderAsync(delivery.Value!.Id, new AssignDeliveryRiderRequest(rider));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Code);

        var waiter = Guid.NewGuid();
        _membership.AddMember(s.TenantId, waiter);
        var session = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, Guid.NewGuid(), WaiterUserId: waiter, CustomerName: "Family",
            CustomerPhone: "03001234567"));
        Assert.True(session.IsSuccess, session.Failure?.Code);

        var result = await s.Service.GetStaffActivityAsync(From, To);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(1, Assert.Single(result.Value!, r => r.UserId == rider).DeliveriesAssigned);
        Assert.Equal(1, Assert.Single(result.Value!, r => r.UserId == waiter).SessionsServed);
    }

    // -- Unpaid bills (list filter) --------------------------------------------

    [Fact]
    public async Task The_payment_status_filter_lists_unpaid_bills_and_composes()
    {
        var s = Build();
        SetDay(7);
        await OrdersSeed.CreatePendingAsync(s, "unpaid-a");
        var paid = await OrdersSeed.CreatePendingAsync(s, "unpaid-b");
        await PayAsync(s, paid, OrderPaymentMethod.Cash, "unpaid-b-pay");
        await OrdersSeed.CreateConfirmedAsync(s, "unpaid-c");

        var unpaid = await s.Service.ListOrdersAsync(new OrderListQuery(PaymentStatus: PaymentStatus.Unpaid));
        Assert.Equal(2, unpaid.TotalCount);
        Assert.All(unpaid.Items, i => Assert.Equal(PaymentStatus.Unpaid, i.PaymentStatus));

        var paidPage = await s.Service.ListOrdersAsync(new OrderListQuery(PaymentStatus: PaymentStatus.Paid));
        Assert.Equal(1, paidPage.TotalCount);
        Assert.Equal(paid.Id, paidPage.Items[0].Id);

        // The filter composes with the existing status filter.
        var unpaidConfirmed = await s.Service.ListOrdersAsync(new OrderListQuery(
            Status: OrderStatus.Confirmed, PaymentStatus: PaymentStatus.Unpaid));
        Assert.Equal(1, unpaidConfirmed.TotalCount);
        Assert.Equal(OrderStatus.Confirmed, unpaidConfirmed.Items[0].Status);
    }

    // -- Guards -------------------------------------------------------------------

    [Fact]
    public async Task Inverted_and_over_long_ranges_answer_validation_on_every_report()
    {
        var s = Build();

        var inverted = new[]
        {
            (await s.Service.GetDailySalesAsync(To, From)).Failure?.Code,
            (await s.Service.GetBranchComparisonAsync(To, From)).Failure?.Code,
            (await s.Service.GetPaymentMethodTotalsAsync(To, From)).Failure?.Code,
            (await s.Service.GetTopProductsAsync(To, From)).Failure?.Code,
            (await s.Service.GetStaffActivityAsync(To, From)).Failure?.Code,
            // B7: the range summary takes the same guard (was unguarded).
            (await s.Service.GetOrderSummaryAsync(To, From)).Failure?.Code,
        };
        Assert.All(inverted, code => Assert.Equal("orders.validation", code));

        // 367 days: one day over the cap — on ALL FIVE operations (R3
        // pre-step L1: the >366-day leg previously asserted only daily +
        // top-products while D-130's verification claimed all five).
        var wideFrom = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var wideTo = new DateTime(2027, 1, 3, 0, 0, 0, DateTimeKind.Utc);
        var daily = await s.Service.GetDailySalesAsync(wideFrom, wideTo);
        Assert.False(daily.IsSuccess);
        Assert.Equal("orders.validation", daily.Failure!.Code);
        Assert.Equal(400, daily.Failure.HttpStatus);
        var top = await s.Service.GetTopProductsAsync(wideFrom, wideTo);
        Assert.False(top.IsSuccess);
        Assert.Equal("orders.validation", top.Failure!.Code);
        Assert.Equal("orders.validation",
            (await s.Service.GetBranchComparisonAsync(wideFrom, wideTo)).Failure?.Code);
        Assert.Equal("orders.validation",
            (await s.Service.GetPaymentMethodTotalsAsync(wideFrom, wideTo)).Failure?.Code);
        Assert.Equal("orders.validation",
            (await s.Service.GetStaffActivityAsync(wideFrom, wideTo)).Failure?.Code);
        Assert.Equal("orders.validation",
            (await s.Service.GetOrderSummaryAsync(wideFrom, wideTo)).Failure?.Code);

        // Exactly 366 days is allowed.
        var edge = await s.Service.GetDailySalesAsync(wideFrom, new DateTime(2027, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        Assert.True(edge.IsSuccess, edge.Failure?.Code);
    }

    [Fact]
    public async Task Without_orders_view_the_reports_fail_and_the_list_answers_empty()
    {
        var s = Build();
        SetDay(7);
        await OrdersSeed.CreatePendingAsync(s, "perm-a");

        var denied = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, new FakeOrdersPermissionChecker(), _tenantStatus, _settings);

        Assert.Equal("orders.forbidden", (await denied.GetDailySalesAsync(From, To)).Failure?.Code);
        Assert.Equal("orders.forbidden", (await denied.GetBranchComparisonAsync(From, To)).Failure?.Code);
        Assert.Equal("orders.forbidden", (await denied.GetPaymentMethodTotalsAsync(From, To)).Failure?.Code);
        Assert.Equal("orders.forbidden", (await denied.GetTopProductsAsync(From, To)).Failure?.Code);
        Assert.Equal("orders.forbidden", (await denied.GetStaffActivityAsync(From, To)).Failure?.Code);

        var page = await denied.ListOrdersAsync(new OrderListQuery(PaymentStatus: PaymentStatus.Unpaid));
        Assert.Equal(0, page.TotalCount);
        Assert.Empty(page.Items);
    }

    [Fact]
    public async Task Staff_activity_carries_the_display_name_from_identity()
    {
        // B7: the name is composed through IUserContactReader; without a
        // reader it stays null and the counts are unchanged.
        var s = Build();
        SetDay(7);
        await OrdersSeed.CreatePendingAsync(s, "name-a");

        var unnamed = await s.Service.GetStaffActivityAsync(From, To);
        Assert.True(unnamed.IsSuccess, unnamed.Failure?.Code);
        Assert.Null(Assert.Single(unnamed.Value!).DisplayName);

        var named = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings,
            contacts: new FakeContactReader(_actor, "Ayesha Khan"));
        var result = await named.GetStaffActivityAsync(From, To);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var row = Assert.Single(result.Value!);
        Assert.Equal(_actor, row.UserId);
        Assert.Equal("Ayesha Khan", row.DisplayName);
        Assert.Equal(1, row.OrdersCreated);
    }

    [Fact]
    public async Task Kitchen_queue_signals_truncation_at_the_cap()
    {
        // B7: cap + total + hasMore — orders behind the cap are a visible
        // number, never silently hidden.
        var s = Build();
        SetDay(7);
        for (var i = 0; i < 101; i++)
            await OrdersSeed.CreateConfirmedAsync(s, $"kitchen-cap-{i}");

        var queue = await s.Service.GetKitchenQueueAsync(s.BranchId);
        Assert.True(queue.IsSuccess, queue.Failure?.Code);
        Assert.Equal(100, queue.Value!.Cap);
        Assert.Equal(100, queue.Value.Orders.Count);
        Assert.Equal(101, queue.Value.TotalCount);
        Assert.True(queue.Value.HasMore);
    }

    private sealed class FakeContactReader : IUserContactReader
    {
        private readonly Guid _userId;
        private readonly string _name;
        public FakeContactReader(Guid userId, string name) { _userId = userId; _name = name; }
        public Task<UserContact?> GetContactAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult<UserContact?>(userId == _userId
                ? new UserContact(null, null, _name) : null);
    }
}
