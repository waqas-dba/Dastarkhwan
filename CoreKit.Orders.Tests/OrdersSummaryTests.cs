using CoreKit.Orders.Contracts;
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
/// figure. The scenario is driven through the real creation, transition and
/// payment surfaces, never seeded rows.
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
        var dispatched = await s.Service.AdvanceFulfillmentAsync(ready.Id,
            new AdvanceFulfillmentRequest(TargetStatus: FulfillmentStatus.Dispatched,
                ExpectedConcurrencyStamp: ready.ConcurrencyStamp));
        Assert.True(dispatched.IsSuccess, dispatched.Failure?.Code);
        var delivered = await s.Service.AdvanceFulfillmentAsync(dispatched.Value!.Id,
            new AdvanceFulfillmentRequest(TargetStatus: FulfillmentStatus.Delivered,
                ExpectedConcurrencyStamp: dispatched.Value.ConcurrencyStamp));
        Assert.True(delivered.IsSuccess, delivered.Failure?.Code);
        await OrdersSeed.TransitionAsync(s, delivered.Value!, OrderStatus.Completed);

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
