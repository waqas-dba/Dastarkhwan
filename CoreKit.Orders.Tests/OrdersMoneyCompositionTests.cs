using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Order money completeness (D-118, F1): the ONE totals composition in
/// CreateOrderAsync — Total = (Subtotal − Discount) + Tax on the discounted
/// base + DeliveryFee (Delivery orders only) — with the fee and tax rate
/// read through Store's IBranchOrderingSettingsReader and every component
/// snapshotted at placement. The fake validator prices the scenario's line
/// at 500 per unit, so the standard StaffRequest (quantity 2) has a
/// subtotal of exactly 1000. Same harness shape as OrdersSummaryTests.
/// COMPILE-VERIFIED ONLY — first executed verdict is CI.
/// </summary>
public sealed class OrdersMoneyCompositionTests : IDisposable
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

    public OrdersMoneyCompositionTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker? permissions = null) => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        permissions ?? _permissions, _tenantStatus, _settings);

    private static CreateStaffOrderRequest Discounted(OrdersScenario s, string key,
        OrderDiscountType type, decimal? value, string? reason, OrderType orderType = OrderType.Takeaway)
        => OrdersSeed.StaffRequest(s, key, orderType: orderType) with
        {
            DiscountType = type,
            DiscountValue = value,
            DiscountReason = reason,
            DeliveryAddress = orderType == OrderType.Delivery ? "House 1, Street 2" : null
        };

    // ------------------------------------------------------------- fee + tax

    [Fact]
    public async Task The_delivery_fee_applies_to_delivery_orders_only()
    {
        _settings.DeliveryFeeAmount = 150m;
        var s = Build();

        var delivery = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "fee-delivery", orderType: OrderType.Delivery) with
            { DeliveryAddress = "House 1, Street 2" });
        Assert.True(delivery.IsSuccess, delivery.Failure?.Code);
        Assert.Equal(1000m, delivery.Value!.Subtotal);
        Assert.Equal(150m, delivery.Value.DeliveryCharge);
        Assert.Equal(1150m, delivery.Value.Total);

        var takeaway = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "fee-takeaway"));
        Assert.True(takeaway.IsSuccess, takeaway.Failure?.Code);
        Assert.Equal(0m, takeaway.Value!.DeliveryCharge);
        Assert.Equal(1000m, takeaway.Value.Total);
    }

    [Fact]
    public async Task Fee_and_tax_changes_after_placement_do_not_move_a_placed_order()
    {
        _settings.DeliveryFeeAmount = 150m;
        _settings.TaxRatePercent = 10m;
        var s = Build();

        var placed = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "snap-1", orderType: OrderType.Delivery) with
            { DeliveryAddress = "House 1, Street 2" });
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        // Subtotal 1000, no discount, tax 100, fee 150.
        Assert.Equal(1250m, placed.Value!.Total);

        // The branch fee and the store tax rate change afterwards...
        _settings.DeliveryFeeAmount = 999m;
        _settings.TaxRatePercent = 50m;

        // ...and the placed order's snapshots are exactly what was charged.
        var reread = await s.Service.GetOrderAsync(placed.Value.Id);
        Assert.True(reread.IsSuccess, reread.Failure?.Code);
        Assert.Equal(150m, reread.Value!.DeliveryCharge);
        Assert.Equal(10m, reread.Value.TaxRatePercent);
        Assert.Equal(100m, reread.Value.TaxAmount);
        Assert.Equal(1250m, reread.Value.Total);
    }

    [Fact]
    public async Task Tax_is_computed_on_the_discounted_base()
    {
        _settings.TaxRatePercent = 10m;
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "tax-base", OrderDiscountType.Percent, 10m, "Loyal customer"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var order = result.Value!;
        Assert.Equal(1000m, order.Subtotal);
        Assert.Equal(100m, order.DiscountAmount);
        // Tax is 10% of (1000 − 100) = 90, NOT 10% of the full subtotal.
        Assert.Equal(90m, order.TaxAmount);
        Assert.Equal(10m, order.TaxRatePercent);
        Assert.Equal(990m, order.Total);
    }

    [Fact]
    public async Task Missing_ordering_settings_fail_placement_closed()
    {
        _settings.ReturnNull = true;
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "no-settings"));

        Assert.False(result.IsSuccess);
        // Missing ordering settings are a composition failure, not an
        // entitlement leg, so E-09's staff-only channel_not_in_plan code
        // does not apply here.
        Assert.Equal("orders.channel_not_eligible", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    // --------------------------------------------------------------- discount

    [Fact]
    public async Task A_percent_discount_rounds_away_from_zero()
    {
        var s = Build();
        // One line at 99.99: 10% is 9.999, which rounds to 10.00
        // AwayFromZero — the module's only rounding point.
        _validator.UnitPrices[s.BurgerItemId] = 99.99m;

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "round-1", OrderDiscountType.Percent, 10m, "Rounding case") with
            { Lines = new[] { new OrderLineRequest(s.BurgerItemId, null, Array.Empty<Guid>(), 1) } });

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(99.99m, result.Value!.Subtotal);
        Assert.Equal(10.00m, result.Value.DiscountAmount);
        Assert.Equal(89.99m, result.Value.Total);
    }

    [Fact]
    public async Task A_fixed_discount_takes_the_amount_off_the_subtotal()
    {
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "fixed-1", OrderDiscountType.FixedAmount, 200m, "Manager's goodwill"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(OrderDiscountType.FixedAmount, result.Value!.DiscountType);
        Assert.Equal(200m, result.Value.DiscountValue);
        Assert.Equal(200m, result.Value.DiscountAmount);
        Assert.Equal("Manager's goodwill", result.Value.DiscountReason);
        Assert.Equal(800m, result.Value.Total);
    }

    [Fact]
    public async Task A_fixed_discount_may_zero_the_goods_but_not_exceed_the_subtotal()
    {
        var s = Build();

        var zeroed = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "fixed-zero", OrderDiscountType.FixedAmount, 1000m, "Full comp"));
        Assert.True(zeroed.IsSuccess, zeroed.Failure?.Code);
        Assert.Equal(0m, zeroed.Value!.Total);

        var over = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "fixed-over", OrderDiscountType.FixedAmount, 1000.01m, "Too much"));
        Assert.False(over.IsSuccess);
        Assert.Equal("orders.validation", over.Failure!.Code);
        Assert.Equal(400, over.Failure.HttpStatus);
    }

    [Fact]
    public async Task A_discount_without_the_discount_permission_is_forbidden()
    {
        // Every creation permission EXCEPT orders.discount.
        var permissions = new FakeOrdersPermissionChecker(allowAll: false,
            OrdersPermissionNames.View, OrdersPermissionNames.Create, OrdersPermissionNames.Update,
            OrdersPermissionNames.KitchenView, OrdersPermissionNames.KitchenUpdate,
            OrdersPermissionNames.PaymentsConfirm, OrdersPermissionNames.BillingView);
        var s = Build(permissions);

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "no-perm", OrderDiscountType.Percent, 10m, "Should not land"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.forbidden", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        // The discount check used the FRESH (cache-bypassing) variant.
        Assert.Contains(OrdersPermissionNames.Discount, permissions.FreshChecks);

        // Nothing was created.
        var summary = await s.Service.GetOrderSummaryAsync(
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.True(summary.IsSuccess, summary.Failure?.Code);
        Assert.Equal(0, summary.Value!.TotalOrders);
    }

    [Fact]
    public async Task A_discount_without_a_reason_is_a_validation_failure()
    {
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "no-reason", OrderDiscountType.Percent, 10m, null));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task A_discount_value_with_more_than_two_decimal_places_is_rejected_never_rounded()
    {
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "dp-1", OrderDiscountType.Percent, 10.005m, "Three decimal places"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
    }

    [Fact]
    public async Task A_percent_discount_above_one_hundred_is_rejected()
    {
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "pct-over", OrderDiscountType.Percent, 100.01m, "Too generous"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
    }

    [Fact]
    public async Task An_undefined_discount_type_is_rejected_and_creates_no_order()
    {
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "undef-type", (OrderDiscountType)99, 10m, "Crafted type"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);

        // Nothing was created.
        var summary = await s.Service.GetOrderSummaryAsync(
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.True(summary.IsSuccess, summary.Failure?.Code);
        Assert.Equal(0, summary.Value!.TotalOrders);
    }

    // ------------------------------------------------------------ public plane

    [Fact]
    public async Task Public_placement_totals_include_tax_and_fee_and_price_changed_compares_against_them()
    {
        _settings.DeliveryFeeAmount = 150m;
        _settings.TaxRatePercent = 10m;
        var s = Build();

        // Subtotal 1000 + tax 100 + fee 150 = 1250: the total the customer
        // saw must be built from the same formula.
        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "pub-money-1") with
            {
                OrderType = OrderType.Delivery,
                DeliveryAddress = "House 1, Street 2",
                ExpectedTotal = 1250m
            });
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var stale = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "pub-money-2") with
            {
                OrderType = OrderType.Delivery,
                DeliveryAddress = "House 1, Street 2",
                ExpectedTotal = 1000m
            });
        Assert.False(stale.IsSuccess);
        Assert.Equal("orders.price_changed", stale.Failure!.Code);
        Assert.Equal(409, stale.Failure.HttpStatus);
    }

    // -------------------------------------------------------------- fingerprint

    [Fact]
    public async Task Replaying_a_key_with_a_different_discount_is_an_idempotency_conflict()
    {
        var s = Build();

        var first = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "fp-1"));
        Assert.True(first.IsSuccess, first.Failure?.Code);

        var replay = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "fp-1", OrderDiscountType.Percent, 10m, "Changed my mind"));
        Assert.False(replay.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", replay.Failure!.Code);
        Assert.Equal(409, replay.Failure.HttpStatus);
    }

    [Fact]
    public async Task Replaying_a_key_with_the_same_discount_returns_the_same_order()
    {
        var s = Build();
        var request = Discounted(s, "fp-2", OrderDiscountType.Percent, 10m, "Same details");

        var first = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(first.IsSuccess, first.Failure?.Code);
        var replay = await s.Service.CreateStaffOrderAsync(request);

        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(first.Value!.Id, replay.Value!.Id);
        Assert.Equal(900m, replay.Value.Total);
    }
}
