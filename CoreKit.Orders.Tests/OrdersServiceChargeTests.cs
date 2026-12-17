using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Service charges (D-133, A-05 — PRD §8): the store's service-charge
/// rate rides the ordering-settings read into the ONE totals composition
/// in CreateOrderAsync — ServiceChargeAmount = Round((Subtotal −
/// Discount) × rate / 100, AwayFromZero), computed on the SAME discounted
/// base as tax, in PARALLEL with it (the charge is not taxed; tax is not
/// charged on it) — and Total gains the term: (Subtotal − Discount) +
/// Tax + ServiceCharge + DeliveryFee. Rate + amount are snapshotted at
/// placement and projected on the detail, both receipts, the running
/// bill and the summary report. The fake validator prices the standard
/// StaffRequest line at 500 per unit (subtotal exactly 1000 at quantity
/// 2; a session line at quantity 1 is exactly 500). Same harness shape
/// as OrdersMoneyCompositionTests / OrdersSessionDiscountTests.
/// </summary>
public sealed class OrdersServiceChargeTests : IDisposable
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
    private readonly FakeTableContextResolver _tableContexts = new();
    private readonly Guid _tableId = Guid.NewGuid();

    public OrdersServiceChargeTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings, _membership, _tableContexts);

    private static CreateStaffOrderRequest Discounted(OrdersScenario s, string key,
        OrderType orderType = OrderType.Takeaway)
        => OrdersSeed.StaffRequest(s, key, orderType: orderType) with
        {
            DiscountType = OrderDiscountType.Percent,
            DiscountValue = 10m,
            DiscountReason = "Loyal customer",
            DeliveryAddress = orderType == OrderType.Delivery ? "House 1, Street 2" : null
        };

    // ------------------------------------------------------------ composition

    [Fact]
    public async Task The_service_charge_composes_on_the_subtotal_when_there_is_no_discount_or_tax()
    {
        _settings.ServiceChargeRatePercent = 5m;
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "sc-plain"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var order = result.Value!;
        Assert.Equal(1000m, order.Subtotal);
        Assert.Equal(5m, order.ServiceChargeRatePercent);
        Assert.Equal(50.00m, order.ServiceChargeAmount);
        Assert.Equal(1050m, order.Total);
    }

    [Fact]
    public async Task The_service_charge_shares_the_discounted_base_with_tax()
    {
        _settings.ServiceChargeRatePercent = 5m;
        _settings.TaxRatePercent = 16m;
        var s = Build();

        // Subtotal 1000 − 10% discount = base 900: SC 5% of 900 = 45.00,
        // tax 16% of 900 = 144.00, total 900 + 144 + 45 = 1089.
        var result = await s.Service.CreateStaffOrderAsync(Discounted(s, "sc-discounted"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var order = result.Value!;
        Assert.Equal(100m, order.DiscountAmount);
        Assert.Equal(45.00m, order.ServiceChargeAmount);
        Assert.Equal(144.00m, order.TaxAmount);
        Assert.Equal(1089m, order.Total);
    }

    [Fact]
    public async Task The_service_charge_is_not_taxed_and_tax_is_not_charged_on_it()
    {
        _settings.ServiceChargeRatePercent = 5m;
        _settings.TaxRatePercent = 16m;
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Discounted(s, "sc-not-taxed"));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var order = result.Value!;

        // The negative pin (D-133 §4.5): tax is Round(900 × 16%) = 144.00 —
        // explicitly NOT Round((900 + 45) × 16%) = 151.20, which is what a
        // stacked formula would produce.
        Assert.Equal(144.00m, order.TaxAmount);
        Assert.NotEqual(151.20m, order.TaxAmount);
        // And the charge is Round(900 × 5%), not Round((900 + 144) × 5%).
        Assert.Equal(45.00m, order.ServiceChargeAmount);
    }

    [Fact]
    public async Task A_half_cent_service_charge_rounds_away_from_zero()
    {
        _settings.ServiceChargeRatePercent = 5m;
        var s = Build();
        // One plain line at 333.33: 5% is 16.6665, which rounds to 16.67
        // AwayFromZero — the module's third rounding point.
        _validator.UnitPrices[s.BurgerItemId] = 333.33m;

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "sc-round") with
        {
            Lines = new[] { new OrderLineRequest(s.BurgerItemId, null, Array.Empty<Guid>(), 1) }
        });

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(333.33m, result.Value!.Subtotal);
        Assert.Equal(16.67m, result.Value.ServiceChargeAmount);
        Assert.Equal(350.00m, result.Value.Total);
    }

    [Fact]
    public async Task A_zero_rate_is_the_pre_A05_total_exactly()
    {
        // The fake's default rate is 0 (no service charge configured):
        // amount 0, rate snapshot 0, and the total is the pre-A-05 formula.
        _settings.TaxRatePercent = 10m;
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "sc-zero"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var order = result.Value!;
        Assert.Equal(0m, order.ServiceChargeRatePercent);
        Assert.Equal(0m, order.ServiceChargeAmount);
        Assert.Equal(1100m, order.Total); // 1000 + 100 tax, nothing else
    }

    [Fact]
    public async Task A_rate_change_after_placement_does_not_move_a_placed_order()
    {
        _settings.ServiceChargeRatePercent = 5m;
        var s = Build();

        var placed = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "sc-freeze"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        Assert.Equal(1050m, placed.Value!.Total);

        _settings.ServiceChargeRatePercent = 20m;

        var reread = await s.Service.GetOrderAsync(placed.Value.Id);
        Assert.True(reread.IsSuccess, reread.Failure?.Code);
        Assert.Equal(5m, reread.Value!.ServiceChargeRatePercent);
        Assert.Equal(50.00m, reread.Value.ServiceChargeAmount);
        Assert.Equal(1050m, reread.Value.Total);
    }

    [Fact]
    public async Task The_service_charge_stacks_with_the_delivery_fee_on_delivery_orders()
    {
        _settings.ServiceChargeRatePercent = 5m;
        _settings.DeliveryFeeAmount = 150m;
        var s = Build();

        var delivery = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "sc-delivery", orderType: OrderType.Delivery) with
            { DeliveryAddress = "House 1, Street 2" });
        Assert.True(delivery.IsSuccess, delivery.Failure?.Code);
        Assert.Equal(50.00m, delivery.Value!.ServiceChargeAmount);
        Assert.Equal(150m, delivery.Value.DeliveryCharge);
        Assert.Equal(1200m, delivery.Value.Total); // 1000 + 50 SC + 150 fee
    }

    [Fact]
    public async Task A_takeaway_order_pays_the_service_charge_without_any_delivery_fee()
    {
        _settings.ServiceChargeRatePercent = 5m;
        _settings.DeliveryFeeAmount = 150m;
        var s = Build();

        var takeaway = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "sc-takeaway"));
        Assert.True(takeaway.IsSuccess, takeaway.Failure?.Code);
        Assert.Equal(0m, takeaway.Value!.DeliveryCharge);
        Assert.Equal(50.00m, takeaway.Value.ServiceChargeAmount); // SC is NOT Delivery-only
        Assert.Equal(1050m, takeaway.Value.Total);
    }

    // ------------------------------------------------------------ ExpectedTotal

    [Fact]
    public async Task Public_expected_total_must_include_the_service_charge()
    {
        _settings.ServiceChargeRatePercent = 5m;
        var s = Build();

        // Subtotal 1000 + SC 50 = 1050: an ExpectedTotal built WITHOUT the
        // service charge is stale the moment the store configures one.
        var stale = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "sc-pub-stale") with { ExpectedTotal = 1000m });
        Assert.False(stale.IsSuccess);
        Assert.Equal("orders.price_changed", stale.Failure!.Code);
        Assert.Equal(409, stale.Failure.HttpStatus);

        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "sc-pub-ok") with { ExpectedTotal = 1050m });
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        // The placement DTO carries no money (the public plane's
        // discipline); the receipt proves the composed total.
        var receipt = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, placed.Value!.OrderNumber, "03007654321", placed.Value.AccessToken);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        Assert.Equal(50.00m, receipt.Value!.ServiceChargeAmount);
        Assert.Equal(1050m, receipt.Value.Total);
    }

    // ---------------------------------------------------------------- receipts

    [Fact]
    public async Task Both_receipts_project_the_service_charge_and_the_identity_holds()
    {
        _settings.ServiceChargeRatePercent = 5m;
        _settings.TaxRatePercent = 16m;
        _settings.DeliveryFeeAmount = 150m;
        var s = Build();

        // 1000 − 100 discount = 900; tax 144; SC 45; fee 150 → total 1239.
        var placed = await s.Service.CreateStaffOrderAsync(Discounted(s, "sc-rcpt", OrderType.Delivery));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        Assert.Equal(1239m, placed.Value!.Total);

        var staff = await s.Service.GetReceiptAsync(placed.Value.Id);
        Assert.True(staff.IsSuccess, staff.Failure?.Code);
        var r = staff.Value!;
        Assert.Equal(5m, r.ServiceChargeRatePercent);
        Assert.Equal(45.00m, r.ServiceChargeAmount);
        Assert.Equal(r.Total,
            (r.Subtotal - r.DiscountAmount) + r.TaxAmount + r.ServiceChargeAmount + r.DeliveryCharge);

        // S-01: the public receipt needs the per-order access token, so
        // its leg is a public placement under the same settings
        // (subtotal 1000 + tax 160 + SC 50 = 1210, takeaway — no
        // delivery fee, no staff discount on the public plane). A
        // staff-placed order has no public credential at all.
        var publicPlaced = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "sc-rcpt-pub") with { ExpectedTotal = 1210m });
        Assert.True(publicPlaced.IsSuccess, publicPlaced.Failure?.Code);
        var pub = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, publicPlaced.Value!.OrderNumber, "03007654321",
            publicPlaced.Value.AccessToken);
        Assert.True(pub.IsSuccess, pub.Failure?.Code);
        var p = pub.Value!;
        Assert.Equal(5m, p.ServiceChargeRatePercent);
        Assert.Equal(50.00m, p.ServiceChargeAmount);
        Assert.Equal(p.Total,
            (p.Subtotal - p.DiscountAmount) + p.TaxAmount + p.ServiceChargeAmount + p.DeliveryCharge);
    }

    // ------------------------------------------------------------- running bill

    [Fact]
    public async Task A_discounted_session_order_carries_the_charge_and_the_bill_sums_live_orders_only()
    {
        _settings.ServiceChargeRatePercent = 5m;
        var s = Build();
        var session = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Family", CustomerPhone: "03001234567"));
        Assert.True(session.IsSuccess, session.Failure?.Code);

        CreateSessionOrderRequest SessionOrder(string key,
            OrderDiscountType type = OrderDiscountType.None, decimal? value = null, string? reason = null)
            => new(
                Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
                IdempotencyKey: OrdersSeed.PadKey(key),
                DiscountType: type, DiscountValue: value, DiscountReason: reason);

        // Order 1 (the B-04 interaction): subtotal 500, 10% discount →
        // base 450, SC 5% of the DISCOUNTED base = 22.50, total 472.50.
        var first = await s.Service.AddSessionOrderAsync(session.Value!.Id,
            SessionOrder("sc-bill-1", OrderDiscountType.Percent, 10m, "Family regulars"));
        Assert.True(first.IsSuccess, first.Failure?.Code);
        Assert.Equal(22.50m, first.Value!.ServiceChargeAmount);
        Assert.Equal(472.50m, first.Value.Total);

        // Order 2: plain 500 → SC 25, total 525.
        var second = await s.Service.AddSessionOrderAsync(session.Value.Id, SessionOrder("sc-bill-2"));
        Assert.True(second.IsSuccess, second.Failure?.Code);
        Assert.Equal(25.00m, second.Value!.ServiceChargeAmount);

        // Order 3: plain 500 → SC 25 — then cancelled, so it is listed on
        // the bill but contributes nothing to the sums.
        var third = await s.Service.AddSessionOrderAsync(session.Value.Id, SessionOrder("sc-bill-3"));
        Assert.True(third.IsSuccess, third.Failure?.Code);
        await OrdersSeed.TransitionAsync(s, third.Value!, OrderStatus.Cancelled);

        var detail = await s.Service.GetTableSessionAsync(session.Value.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        var bill = detail.Value!.Bill;
        Assert.Equal(3, bill.Orders.Count);
        Assert.Equal(22.50m, bill.Orders.Single(o => o.OrderId == first.Value.Id).ServiceChargeAmount);
        Assert.Equal(25.00m, bill.Orders.Single(o => o.OrderId == second.Value.Id).ServiceChargeAmount);
        Assert.Equal(47.50m, bill.ServiceChargeAmount); // live orders only
        Assert.Equal(997.50m, bill.Total); // 472.50 + 525
        Assert.Equal(bill.Total,
            (bill.Subtotal - bill.DiscountAmount) + bill.TaxAmount + bill.ServiceChargeAmount + bill.DeliveryCharge);
    }

    // ----------------------------------------------------------------- summary

    [Fact]
    public async Task The_summary_aggregates_the_service_charge_over_completed_orders_only()
    {
        _settings.ServiceChargeRatePercent = 5m;
        _settings.TaxRatePercent = 16m;
        var s = Build();

        // A: discounted takeaway driven to Completed — 1000 − 100 = 900;
        // tax 144; SC 45; total 1089.
        var a = await s.Service.CreateStaffOrderAsync(Discounted(s, "sc-sum-a"));
        Assert.True(a.IsSuccess, a.Failure?.Code);
        Assert.Equal(1089m, a.Value!.Total);
        var ready = await OrdersSeed.TransitionAsync(s,
            await OrdersSeed.TransitionAsync(s,
                await OrdersSeed.TransitionAsync(s, a.Value, OrderStatus.Confirmed),
                OrderStatus.Preparing),
            OrderStatus.Ready);
        var handedOver = await s.Service.AdvanceFulfillmentAsync(ready.Id,
            new AdvanceFulfillmentRequest(TargetStatus: FulfillmentStatus.HandedOver,
                ExpectedConcurrencyStamp: ready.ConcurrencyStamp));
        Assert.True(handedOver.IsSuccess, handedOver.Failure?.Code);
        await OrdersSeed.TransitionAsync(s, handedOver.Value!, OrderStatus.Completed);

        // B: a plain order left Pending — its SC (50) must NOT enter the
        // Completed-only breakout.
        var b = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "sc-sum-b"));
        Assert.True(b.IsSuccess, b.Failure?.Code);
        Assert.Equal(50.00m, b.Value!.ServiceChargeAmount);

        var summary = await s.Service.GetOrderSummaryAsync(
            new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc));
        Assert.True(summary.IsSuccess, summary.Failure?.Code);
        var report = summary.Value!;

        Assert.Equal(45.00m, report.ServiceChargeAmountTotal);
        Assert.Equal(1089m, report.SalesTotal);
        // The full D-133 reconciliation identity.
        Assert.Equal(
            report.SubtotalTotal - report.DiscountAmountTotal + report.TaxAmountTotal
                + report.ServiceChargeAmountTotal + report.DeliveryChargeTotal,
            report.SalesTotal);
    }
}
