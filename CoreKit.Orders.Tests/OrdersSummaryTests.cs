using CoreKit.Delivery.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// The reporting summary (design §10, ORD-17 test (d)): GetOrderSummaryAsync
/// counts SALES from Completed orders only, while collected (money actually
/// recorded through the payment path) and outstanding are computed over the
/// live orders — cancelled/rejected orders contribute to neither money
/// figure. The original scenarios are driven through the real creation,
/// transition and payment surfaces. The FQA-019 tests below seed rows
/// directly (the OrdersRefundTests legacy-row precedent): the mixed
/// paid/refunded/dead-cash states they pin cannot all be reached through
/// current service paths, and every expected figure is hand-computed from
/// the seeded rows so the one-grouped-query consolidation must reproduce
/// the old 17-query semantics to the paisa.
/// </summary>
public sealed class OrdersSummaryTests : IDisposable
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
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();

    public OrdersSummaryTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings);

    [Fact]
    public async Task The_summary_counts_completed_sales_and_splits_collected_from_outstanding()
    {
        var s = Build();

        // A: completed AND paid in full — total 1000 (2 × the fake validator's
        // 500). Sales +1000, collected +1000, outstanding +0.
        var completed = await OrdersSeed.CreateCompletedAsync(s, "sum-a");
        Assert.Equal(1000m, completed.Total);
        var paidA = await s.Service.RecordPaymentAsync(completed.Id,
            new RecordOrderPaymentRequest(Amount: completed.Total, Method: OrderPaymentMethod.Cash,
                IdempotencyKey: "sum-a-collection"));
        Assert.True(paidA.IsSuccess, paidA.Failure?.Code);

        // B: confirmed, unpaid — total 500 (quantity 1). Not a sale yet;
        // collected +0, outstanding +500.
        var pendingB = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "sum-b", quantity: 1));
        Assert.True(pendingB.IsSuccess, pendingB.Failure?.Code);
        var confirmedB = await OrdersSeed.TransitionAsync(s, pendingB.Value!, OrderStatus.Confirmed);
        Assert.Equal(500m, confirmedB.Total);

        // C: cancelled while pending — total 1000, but a dead order: it counts
        // in TotalOrders and CountByStatus only, in NEITHER money figure.
        var pendingC = await OrdersSeed.CreatePendingAsync(s, "sum-c");
        await OrdersSeed.TransitionAsync(s, pendingC, OrderStatus.Cancelled);

        var summary = await s.Service.GetOrderSummaryAsync(
            new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc));

        Assert.True(summary.IsSuccess, summary.Failure?.Code);
        var report = summary.Value!;
        Assert.Equal(3, report.TotalOrders);
        Assert.Equal(1, report.CountByStatus[OrderStatus.Completed]);
        Assert.Equal(1, report.CountByStatus[OrderStatus.Confirmed]);
        Assert.Equal(1, report.CountByStatus[OrderStatus.Cancelled]);
        // Completed-only sales: B's confirmed 500 and C's cancelled 1000 are
        // NOT sales.
        Assert.Equal(1000m, report.SalesTotal);
        // Collected is recorded money only (A's payment); outstanding is the
        // live unpaid balance (B's 500) — C's cancelled total is excluded.
        Assert.Equal(1000m, report.CollectedAmount);
        Assert.Equal(500m, report.OutstandingAmount);
        Assert.Equal("PKR", report.Currency);
    }

    [Fact]
    public async Task The_money_breakouts_reconcile_over_completed_orders_only()
    {
        // D-118 (F1): the four breakouts aggregate the SAME Completed set
        // SalesTotal counts, so SalesTotal == SubtotalTotal −
        // DiscountAmountTotal + TaxAmountTotal + DeliveryChargeTotal.
        _settings.TaxRatePercent = 10m;
        _settings.DeliveryFeeAmount = 150m;
        var s = Build();

        // A: takeaway, 10% discount — subtotal 1000, discount 100, tax 90,
        // no fee, total 990. Driven to Completed.
        var a = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "brk-a") with
        {
            DiscountType = OrderDiscountType.Percent, DiscountValue = 10m, DiscountReason = "Loyal customer"
        });
        Assert.True(a.IsSuccess, a.Failure?.Code);
        Assert.Equal(990m, a.Value!.Total);
        await CompleteTakeawayAsync(s, a.Value);

        // B: delivery, quantity 1 — subtotal 500, no discount, tax 50,
        // fee 150, total 700. Driven to Completed through dispatch/delivered.
        var b = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "brk-b", orderType: OrderType.Delivery, quantity: 1) with
            { DeliveryAddress = "House 1, Street 2" });
        Assert.True(b.IsSuccess, b.Failure?.Code);
        Assert.Equal(700m, b.Value!.Total);
        var ready = await OrdersSeed.TransitionAsync(s,
            await OrdersSeed.TransitionAsync(s,
                await OrdersSeed.TransitionAsync(s, b.Value, OrderStatus.Confirmed),
                OrderStatus.Preparing),
            OrderStatus.Ready);
        var dispatched = await s.Delivery.TransitionAsync(ready.Id,
            new DeliveryTransitionRequest(DeliveryStatus.Dispatched));
        Assert.True(dispatched.IsSuccess, dispatched.Failure?.Code);
        var delivered = await s.Delivery.TransitionAsync(ready.Id,
            new DeliveryTransitionRequest(DeliveryStatus.Delivered));
        Assert.True(delivered.IsSuccess, delivered.Failure?.Code);
        var deliveredOrder = (await s.Service.GetOrderAsync(ready.Id)).Value!;
        deliveredOrder = await OrdersSeed.CollectCodAsync(s, deliveredOrder); // D-149
        await OrdersSeed.TransitionAsync(s, deliveredOrder, OrderStatus.Completed);

        // C: a discounted order left Pending — its money must NOT enter
        // any breakout (it is not a sale).
        var c = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "brk-c") with
        {
            DiscountType = OrderDiscountType.FixedAmount, DiscountValue = 300m, DiscountReason = "Pending comp"
        });
        Assert.True(c.IsSuccess, c.Failure?.Code);

        var summary = await s.Service.GetOrderSummaryAsync(
            new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc));
        Assert.True(summary.IsSuccess, summary.Failure?.Code);
        var report = summary.Value!;

        Assert.Equal(1500m, report.SubtotalTotal);
        Assert.Equal(100m, report.DiscountAmountTotal);
        Assert.Equal(140m, report.TaxAmountTotal);
        Assert.Equal(150m, report.DeliveryChargeTotal);
        Assert.Equal(1690m, report.SalesTotal);
        Assert.Equal(
            report.SubtotalTotal - report.DiscountAmountTotal + report.TaxAmountTotal + report.DeliveryChargeTotal,
            report.SalesTotal);
    }

    // -- FQA-019: one grouped aggregate query must reproduce every figure
    // the previous 17 sequential aggregates produced. ---------------------

    private static readonly DateTime RangeFrom = new(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime RangeTo = new(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>One directly-seeded order row; money defaults to zero so a
    /// call site states only the figures it means to contribute.</summary>
    private static Order Row(OrdersScenario s, int n, OrderStatus status,
        OrderChannel channel = OrderChannel.Staff, OrderType type = OrderType.Takeaway,
        Guid? branchId = null, decimal subtotal = 0m, decimal discount = 0m,
        decimal tax = 0m, decimal delivery = 0m, decimal service = 0m,
        decimal total = 0m, decimal paid = 0m, decimal refunded = 0m,
        string currency = "PKR", DateTime? createdUtc = null) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = s.TenantId,
        StoreId = s.StoreId,
        BranchId = branchId ?? s.BranchId,
        OrderNumber = $"DK-main-20261208-{n:D4}",
        Channel = channel,
        OrderType = type,
        OrderStatus = status,
        PaymentStatus = PaymentStatus.Paid,
        FulfillmentStatus = FulfillmentStatus.AwaitingPickup,
        CustomerName = "Summary Customer",
        CustomerPhone = "+923001234567",
        Subtotal = subtotal,
        DiscountAmount = discount,
        TaxAmount = tax,
        DeliveryCharge = delivery,
        ServiceChargeAmount = service,
        Total = total,
        Currency = currency,
        AmountPaid = paid,
        AmountRefunded = refunded,
        IdempotencyKey = $"fqa019-{n}",
        IdempotencyFingerprint = new string('a', 64),
        ConcurrencyStamp = Guid.NewGuid(),
        CreatedAtUtc = createdUtc ?? new DateTime(2026, 12, 8, 11, 0, 0, DateTimeKind.Utc),
    };

    private async Task SeedAsync(params Order[] rows)
    {
        _db.Orders.AddRange(rows);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Every_figure_matches_hand_computed_totals_over_mixed_states()
    {
        var s = Build();
        var otherBranch = Guid.NewGuid();
        await SeedAsync(
            // 1: Completed, paid in full. 1000 − 100 + 90 + 45 = 1035.
            Row(s, 1, OrderStatus.Completed, subtotal: 1000m, discount: 100m,
                tax: 90m, service: 45m, total: 1035m, paid: 1035m),
            // 2: Completed, partial pay + partial refund: net 750, owing 1600.
            Row(s, 2, OrderStatus.Completed, OrderChannel.Website, OrderType.Delivery,
                subtotal: 2000m, tax: 200m, delivery: 150m, total: 2350m,
                paid: 1000m, refunded: 250m),
            // 3: Confirmed delivery, part-paid: net 200, owing 500.
            Row(s, 3, OrderStatus.Confirmed, OrderChannel.WhatsApp, OrderType.Delivery,
                subtotal: 500m, tax: 50m, delivery: 150m, total: 700m, paid: 200m),
            // 4: Preparing dine-in, unpaid: owing 828. Its breakouts must
            // NOT enter the Completed-only breakout totals.
            Row(s, 4, OrderStatus.Preparing, type: OrderType.DineIn,
                subtotal: 800m, discount: 80m, tax: 72m, service: 36m, total: 828m),
            // 5: Pending, paid then fully refunded: net 0, owing 300;
            // the refund still counts in RefundedAmount.
            Row(s, 5, OrderStatus.PendingConfirmation, OrderChannel.Website,
                subtotal: 300m, total: 300m, paid: 300m, refunded: 300m),
            // 6: Ready walk-in, overpaid: net 500, balance −50 (never clamped).
            Row(s, 6, OrderStatus.Ready, type: OrderType.WalkIn,
                subtotal: 450m, total: 450m, paid: 500m),
            // 7: Cancelled holding cash (legacy shape): held 500.
            Row(s, 7, OrderStatus.Cancelled, subtotal: 700m, total: 700m,
                paid: 700m, refunded: 200m),
            // 8: Rejected, fully refunded: held 0, refunded +900.
            Row(s, 8, OrderStatus.Rejected, OrderChannel.Website, OrderType.Delivery,
                subtotal: 900m, total: 900m, paid: 900m, refunded: 900m),
            // 9: Cancelled on ANOTHER branch, cash held: held +111 —
            // the unfiltered summary spans branches.
            Row(s, 9, OrderStatus.Cancelled, OrderChannel.WhatsApp, OrderType.Delivery,
                branchId: otherBranch, subtotal: 111m, total: 111m, paid: 111m),
            // 10: Completed but OUTSIDE the range — counts nowhere.
            Row(s, 10, OrderStatus.Completed, subtotal: 9999m, total: 9999m,
                paid: 9999m, createdUtc: new DateTime(2026, 12, 20, 11, 0, 0, DateTimeKind.Utc)));

        var summary = await s.Service.GetOrderSummaryAsync(RangeFrom, RangeTo);

        Assert.True(summary.IsSuccess, summary.Failure?.Code);
        var r = summary.Value!;
        Assert.Equal(RangeFrom, r.FromUtc);
        Assert.Equal(RangeTo, r.ToUtc);
        Assert.Null(r.BranchId);
        Assert.Equal(9, r.TotalOrders);
        Assert.Equal(7, r.CountByStatus.Count);
        Assert.Equal(2, r.CountByStatus[OrderStatus.Completed]);
        Assert.Equal(1, r.CountByStatus[OrderStatus.Confirmed]);
        Assert.Equal(1, r.CountByStatus[OrderStatus.Preparing]);
        Assert.Equal(1, r.CountByStatus[OrderStatus.PendingConfirmation]);
        Assert.Equal(1, r.CountByStatus[OrderStatus.Ready]);
        Assert.Equal(2, r.CountByStatus[OrderStatus.Cancelled]);
        Assert.Equal(1, r.CountByStatus[OrderStatus.Rejected]);
        Assert.Equal(3, r.CountByChannel.Count);
        Assert.Equal(4, r.CountByChannel[OrderChannel.Staff]);
        Assert.Equal(3, r.CountByChannel[OrderChannel.Website]);
        Assert.Equal(2, r.CountByChannel[OrderChannel.WhatsApp]);
        Assert.Equal(4, r.CountByType.Count);
        Assert.Equal(3, r.CountByType[OrderType.Takeaway]);
        Assert.Equal(4, r.CountByType[OrderType.Delivery]);
        Assert.Equal(1, r.CountByType[OrderType.DineIn]);
        Assert.Equal(1, r.CountByType[OrderType.WalkIn]);
        // Completed-only sales: 1035 + 2350.
        Assert.Equal(3385m, r.SalesTotal);
        // Live net collected: 1035 + 750 + 200 + 0 + 0 + 500.
        Assert.Equal(2485m, r.CollectedAmount);
        // Live balances: 0 + 1600 + 500 + 828 + 300 − 50.
        Assert.Equal(3178m, r.OutstandingAmount);
        Assert.Equal("PKR", r.Currency);
        // Dead held cash: 500 + 0 + 111.
        Assert.Equal(611m, r.HeldOnCancelledAmount);
        // Refunds across ALL statuses: 250 + 300 + 200 + 900.
        Assert.Equal(1650m, r.RefundedAmount);
        // Completed-only breakouts (rows 1+2), reconciling to SalesTotal.
        Assert.Equal(3000m, r.SubtotalTotal);
        Assert.Equal(100m, r.DiscountAmountTotal);
        Assert.Equal(290m, r.TaxAmountTotal);
        Assert.Equal(150m, r.DeliveryChargeTotal);
        Assert.Equal(45m, r.ServiceChargeAmountTotal);
        Assert.Equal(r.SubtotalTotal - r.DiscountAmountTotal + r.TaxAmountTotal
            + r.ServiceChargeAmountTotal + r.DeliveryChargeTotal, r.SalesTotal);
        // Due = Completed owing (0 + 1600); unfinished = the rest of live.
        Assert.Equal(1600m, r.OutstandingDueAmount);
        Assert.Equal(1578m, r.OutstandingUnfinishedAmount);
        Assert.Equal(r.OutstandingAmount,
            r.OutstandingDueAmount + r.OutstandingUnfinishedAmount);
    }

    [Fact]
    public async Task An_empty_range_answers_zeros_empty_counts_and_pkr()
    {
        var s = Build();

        var summary = await s.Service.GetOrderSummaryAsync(RangeFrom, RangeTo, s.BranchId);

        Assert.True(summary.IsSuccess, summary.Failure?.Code);
        var r = summary.Value!;
        Assert.Equal(s.BranchId, r.BranchId);
        Assert.Equal(0, r.TotalOrders);
        Assert.Empty(r.CountByStatus);
        Assert.Empty(r.CountByChannel);
        Assert.Empty(r.CountByType);
        Assert.Equal(0m, r.SalesTotal);
        Assert.Equal(0m, r.CollectedAmount);
        Assert.Equal(0m, r.OutstandingAmount);
        Assert.Equal("PKR", r.Currency);
        Assert.Equal(0m, r.HeldOnCancelledAmount);
        Assert.Equal(0m, r.RefundedAmount);
        Assert.Equal(0m, r.SubtotalTotal);
        Assert.Equal(0m, r.DiscountAmountTotal);
        Assert.Equal(0m, r.TaxAmountTotal);
        Assert.Equal(0m, r.DeliveryChargeTotal);
        Assert.Equal(0m, r.ServiceChargeAmountTotal);
        Assert.Equal(0m, r.OutstandingDueAmount);
        Assert.Equal(0m, r.OutstandingUnfinishedAmount);
    }

    [Fact]
    public async Task The_branch_filter_scopes_every_figure_to_that_branch()
    {
        var s = Build();
        var otherBranch = Guid.NewGuid();
        await SeedAsync(
            Row(s, 1, OrderStatus.Completed, subtotal: 1000m, total: 1000m, paid: 1000m),
            Row(s, 2, OrderStatus.Completed, branchId: otherBranch,
                subtotal: 2000m, total: 2000m, paid: 500m),
            Row(s, 3, OrderStatus.Confirmed, branchId: otherBranch,
                subtotal: 300m, total: 300m));

        var other = (await s.Service.GetOrderSummaryAsync(RangeFrom, RangeTo, otherBranch)).Value!;
        Assert.Equal(otherBranch, other.BranchId);
        Assert.Equal(2, other.TotalOrders);
        Assert.Equal(1, other.CountByStatus[OrderStatus.Completed]);
        Assert.Equal(1, other.CountByStatus[OrderStatus.Confirmed]);
        Assert.Equal(2000m, other.SalesTotal);
        Assert.Equal(500m, other.CollectedAmount);
        Assert.Equal(1800m, other.OutstandingAmount);
        Assert.Equal(1500m, other.OutstandingDueAmount);
        Assert.Equal(300m, other.OutstandingUnfinishedAmount);

        var main = (await s.Service.GetOrderSummaryAsync(RangeFrom, RangeTo, s.BranchId)).Value!;
        Assert.Equal(1, main.TotalOrders);
        Assert.Equal(1000m, main.SalesTotal);
        Assert.Equal(1000m, main.CollectedAmount);
        Assert.Equal(0m, main.OutstandingAmount);
    }

    [Fact]
    public async Task Authorized_branch_restriction_narrows_the_summary()
    {
        var s = Build();
        var otherBranch = Guid.NewGuid();
        await SeedAsync(
            Row(s, 1, OrderStatus.Completed, subtotal: 1000m, total: 1000m, paid: 1000m),
            Row(s, 2, OrderStatus.Completed, branchId: otherBranch,
                subtotal: 2000m, total: 2000m, paid: 2000m));

        // Same tenant/fakes, but the caller holds orders.view in the main
        // branch only (D-153): the other branch's sale must not appear,
        // even with no explicit branch filter.
        var branchOnly = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, _permissions, _tenantStatus,
            orderingSettings: _settings,
            branchGuard: new FakeBranchAccessGuard()
                .GrantBranch(OrdersPermissionNames.View, s.BranchId));
        var restricted = (await branchOnly.GetOrderSummaryAsync(RangeFrom, RangeTo)).Value!;
        Assert.Equal(1, restricted.TotalOrders);
        Assert.Equal(1000m, restricted.SalesTotal);
        Assert.Equal(1000m, restricted.CollectedAmount);

        // No authorized branch at all: the filter matches nothing and the
        // summary is the empty-range answer, not an error or a leak.
        var noBranch = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, _permissions, _tenantStatus,
            orderingSettings: _settings,
            branchGuard: new FakeBranchAccessGuard());
        var empty = (await noBranch.GetOrderSummaryAsync(RangeFrom, RangeTo)).Value!;
        Assert.Equal(0, empty.TotalOrders);
        Assert.Equal(0m, empty.SalesTotal);
        Assert.Empty(empty.CountByStatus);
        Assert.Equal("PKR", empty.Currency);
    }

    [Fact]
    public async Task Currency_is_the_smallest_code_present_not_an_arbitrary_row()
    {
        // FQA-019 tightening of previously undefined behaviour: the old
        // unordered FirstOrDefault answered whichever row the database
        // happened to return first from a mixed-currency range. Now the
        // pick is deterministic — smallest code present — while a
        // single-currency range still answers that currency.
        var s = Build();
        var otherBranch = Guid.NewGuid();
        await SeedAsync(
            Row(s, 1, OrderStatus.Completed, subtotal: 100m, total: 100m,
                paid: 100m, currency: "USD"),
            Row(s, 2, OrderStatus.Completed, branchId: otherBranch,
                subtotal: 100m, total: 100m, paid: 100m, currency: "EUR"));

        var mixed = (await s.Service.GetOrderSummaryAsync(RangeFrom, RangeTo)).Value!;
        Assert.Equal("EUR", mixed.Currency);
        var single = (await s.Service.GetOrderSummaryAsync(RangeFrom, RangeTo, s.BranchId)).Value!;
        Assert.Equal("USD", single.Currency);
    }

    private static async Task CompleteTakeawayAsync(OrdersScenario s, OrderDetailDto order)
    {
        var ready = await OrdersSeed.TransitionAsync(s,
            await OrdersSeed.TransitionAsync(s,
                await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed),
                OrderStatus.Preparing),
            OrderStatus.Ready);
        var handedOver = await s.Service.AdvanceFulfillmentAsync(ready.Id,
            new AdvanceFulfillmentRequest(TargetStatus: FulfillmentStatus.HandedOver,
                ExpectedConcurrencyStamp: ready.ConcurrencyStamp));
        Assert.True(handedOver.IsSuccess, handedOver.Failure?.Code);
        await OrdersSeed.TransitionAsync(s, handedOver.Value!, OrderStatus.Completed);
    }
}
