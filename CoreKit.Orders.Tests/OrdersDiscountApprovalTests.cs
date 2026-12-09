using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Discount approval tier (D-124, B-03): while the store configures a
/// DiscountApprovalThresholdPercent (read through the ordering-settings
/// port, like the tax rate), a discount whose effective percentage of the
/// subtotal EXCEEDS the threshold requires the caller to also hold
/// discounts.approve — fresh-checked in the shared CreateOrderAsync
/// discount guard — else orders.discount_approval_required (403) and no
/// order. Percent discounts compare directly; fixed amounts compare as
/// their percentage of the subtotal. The threshold in effect and whether
/// approval was exercised are snapshotted onto the order. A null threshold
/// preserves the pre-B-03 behaviour exactly. The fake validator prices the
/// scenario's standard line at a subtotal of exactly 1000. Same harness
/// shape as OrdersMoneyCompositionTests.
/// </summary>
public sealed class OrdersDiscountApprovalTests : IDisposable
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
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();

    public OrdersDiscountApprovalTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    /// <summary>A caller who may create and discount but may NOT approve
    /// above-threshold discounts.</summary>
    private static FakeOrdersPermissionChecker WithoutApprove() => new(allowAll: false,
        OrdersPermissionNames.Create, OrdersPermissionNames.View, OrdersPermissionNames.Update,
        OrdersPermissionNames.Discount);

    /// <summary>The same caller, additionally holding discounts.approve.</summary>
    private static FakeOrdersPermissionChecker WithApprove() => new(allowAll: false,
        OrdersPermissionNames.Create, OrdersPermissionNames.View, OrdersPermissionNames.Update,
        OrdersPermissionNames.Discount, OrdersPermissionNames.DiscountsApprove);

    private OrdersScenario Build(FakeOrdersPermissionChecker permissions) => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        permissions, _tenantStatus, _settings);

    private static CreateStaffOrderRequest Discounted(OrdersScenario s, string key,
        OrderDiscountType type, decimal? value)
        => OrdersSeed.StaffRequest(s, key) with
        {
            DiscountType = type,
            DiscountValue = value,
            DiscountReason = "Loyal customer"
        };

    private async Task<int> OrderCountAsync()
        => await _db.Orders.IgnoreQueryFilters().CountAsync();

    [Fact]
    public async Task A_percent_discount_below_the_threshold_needs_no_approval()
    {
        _settings.DiscountApprovalThresholdPercent = 20m;
        var s = Build(WithoutApprove());

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "appr-below", OrderDiscountType.Percent, 10m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(100m, result.Value!.DiscountAmount);
        Assert.Equal(20m, result.Value.DiscountApprovalThresholdPercent);
        Assert.False(result.Value.DiscountApprovalExercised);
    }

    [Fact]
    public async Task A_percent_discount_exactly_at_the_threshold_needs_no_approval()
    {
        _settings.DiscountApprovalThresholdPercent = 20m;
        var s = Build(WithoutApprove());

        // "Exceeds" is strict: at the threshold the tier does not bite.
        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "appr-at", OrderDiscountType.Percent, 20m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.False(result.Value!.DiscountApprovalExercised);
    }

    [Fact]
    public async Task A_percent_discount_above_the_threshold_without_approval_is_refused_and_creates_nothing()
    {
        _settings.DiscountApprovalThresholdPercent = 20m;
        var s = Build(WithoutApprove());

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "appr-above", OrderDiscountType.Percent, 30m));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.discount_approval_required", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        Assert.Equal(0, await OrderCountAsync());
    }

    [Fact]
    public async Task A_percent_discount_above_the_threshold_with_approval_succeeds_and_snapshots_the_exercise()
    {
        _settings.DiscountApprovalThresholdPercent = 20m;
        var checker = WithApprove();
        var s = Build(checker);

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "appr-approved", OrderDiscountType.Percent, 30m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(300m, result.Value!.DiscountAmount);
        Assert.Equal(20m, result.Value.DiscountApprovalThresholdPercent);
        Assert.True(result.Value.DiscountApprovalExercised);
        // The approval check was the FRESH check, like every write guard.
        Assert.Contains(OrdersPermissionNames.DiscountsApprove, checker.FreshChecks);
    }

    [Fact]
    public async Task A_fixed_discount_compares_as_its_percentage_of_the_subtotal()
    {
        _settings.DiscountApprovalThresholdPercent = 20m;
        var s = Build(WithoutApprove());

        // 150 off a 1000 subtotal is 15% — below the tier.
        var below = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "appr-fixed-below", OrderDiscountType.FixedAmount, 150m));
        Assert.True(below.IsSuccess, below.Failure?.Code);
        Assert.False(below.Value!.DiscountApprovalExercised);

        // 250 off 1000 is 25% — above the tier, refused without approval.
        var above = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "appr-fixed-above", OrderDiscountType.FixedAmount, 250m));
        Assert.False(above.IsSuccess);
        Assert.Equal("orders.discount_approval_required", above.Failure!.Code);
        Assert.Equal(1, await OrderCountAsync()); // only the below-tier order exists
    }

    [Fact]
    public async Task A_fixed_discount_above_the_threshold_with_approval_succeeds()
    {
        _settings.DiscountApprovalThresholdPercent = 20m;
        var s = Build(WithApprove());

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "appr-fixed-approved", OrderDiscountType.FixedAmount, 250m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(250m, result.Value!.DiscountAmount);
        Assert.True(result.Value.DiscountApprovalExercised);
    }

    [Fact]
    public async Task With_no_threshold_configured_any_discount_applies_with_orders_discount_alone()
    {
        // _settings.DiscountApprovalThresholdPercent stays null — the
        // pre-B-03 behaviour for every existing tenant.
        var s = Build(WithoutApprove());

        var result = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "appr-none", OrderDiscountType.Percent, 90m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Null(result.Value!.DiscountApprovalThresholdPercent);
        Assert.False(result.Value.DiscountApprovalExercised);
    }

    [Fact]
    public async Task A_threshold_change_after_placement_does_not_move_a_placed_orders_snapshot()
    {
        _settings.DiscountApprovalThresholdPercent = 20m;
        var s = Build(WithApprove());
        var placed = await s.Service.CreateStaffOrderAsync(
            Discounted(s, "appr-snap", OrderDiscountType.Percent, 30m));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        _settings.DiscountApprovalThresholdPercent = 5m;

        var reread = await s.Service.GetOrderAsync(placed.Value!.Id);
        Assert.True(reread.IsSuccess, reread.Failure?.Code);
        Assert.Equal(20m, reread.Value!.DiscountApprovalThresholdPercent);
        Assert.True(reread.Value.DiscountApprovalExercised);
    }
}
