using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Public-plane placement (design §10/§16): a guest order resolves store and
/// branch through Store's public lookup with identical failures for unknown
/// and hidden slugs (no enumeration oracle, the ST-09 pattern), is priced by
/// the validator alone, and — when the client's expected total is stale —
/// answers orders.price_changed and creates NOTHING.
/// </summary>
public sealed class OrdersPublicPlacementTests : IDisposable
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

    public OrdersPublicPlacementTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus);

    [Fact]
    public async Task A_valid_public_guest_order_is_placed_and_returns_only_number_and_status()
    {
        var s = Build();
        _validator.UnitPrices[s.BurgerItemId] = 790m;

        var result = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, OrdersSeed.PublicRequest(s, "pub-1", expectedTotal: 1580m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.False(string.IsNullOrWhiteSpace(result.Value!.OrderNumber));
        Assert.Equal(OrderStatus.PendingConfirmation, result.Value.Status);

        // The order exists on the tenant plane, priced by the validator alone.
        var page = await s.Service.ListOrdersAsync(new OrderListQuery());
        var summary = Assert.Single(page.Items);
        Assert.Equal(result.Value.OrderNumber, summary.OrderNumber);
        Assert.Equal(OrderChannel.Website, summary.Channel);
        Assert.Equal(1580m, summary.Total);
        Assert.Equal(PaymentStatus.Unpaid, summary.PaymentStatus);
    }

    [Fact]
    public async Task A_stale_expected_total_answers_price_changed_and_creates_nothing()
    {
        var s = Build();
        _validator.UnitPrices[s.BurgerItemId] = 790m; // current published total: 1580

        var result = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "pub-stale", expectedTotal: 1000m));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.price_changed", result.Failure!.Code);
        Assert.Equal(0, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task A_matching_expected_total_places_the_order()
    {
        var s = Build();
        _validator.UnitPrices[s.BurgerItemId] = 790m;

        var result = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "pub-fresh", expectedTotal: 1580m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
    }

    [Fact]
    public async Task An_unknown_slug_and_an_unknown_branch_fail_identically()
    {
        var s = Build();

        var badSlug = await s.Service.PlacePublicOrderAsync(
            "no-such-store", OrdersSeed.BranchCode, OrdersSeed.PublicRequest(s, "pub-x1"));
        var badBranch = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, "no-such-branch", OrdersSeed.PublicRequest(s, "pub-x2"));

        Assert.False(badSlug.IsSuccess);
        Assert.False(badBranch.IsSuccess);
        // No oracle: the two failures are indistinguishable.
        Assert.Equal(badSlug.Failure!.Code, badBranch.Failure!.Code);
        Assert.Equal(0, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task Public_status_lookup_requires_the_order_phone()
    {
        var s = Build();
        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, OrdersSeed.PublicRequest(s, "pub-status"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var found = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, placed.Value!.OrderNumber, "03007654321", placed.Value.AccessToken);
        Assert.True(found.IsSuccess, found.Failure?.Code);
        Assert.Equal(placed.Value.OrderNumber, found.Value!.OrderNumber);
        Assert.Equal(OrderStatus.PendingConfirmation, found.Value.Status);

        var wrongPhone = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, placed.Value.OrderNumber, "03009999999", placed.Value.AccessToken);
        Assert.False(wrongPhone.IsSuccess);
    }

    [Theory]
    [InlineData(OrderType.WalkIn)]
    [InlineData(OrderType.DineIn)]
    [InlineData((OrderType)99)]
    public async Task A_non_public_order_type_is_refused_and_creates_nothing(OrderType type)
    {
        // Public-ordering program (audit S4): the anonymous plane mints
        // takeaway/delivery only — WalkIn/DineIn/undefined types are a
        // request-shape refusal (orders.validation), never a persisted
        // order with a type the customer plane must not create.
        var s = Build();
        var result = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, $"pub-type-{(int)type}") with { OrderType = type });

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
        Assert.Equal(0, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }
}
