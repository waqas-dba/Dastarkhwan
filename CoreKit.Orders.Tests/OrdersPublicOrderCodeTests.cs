using CoreKit.Catalog.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Public order-code placement (D-123, B-01): the website and QR dine-in
/// planes accept lines addressed by the public menu's order codes when Guids
/// are absent, resolving them through Catalog's ICatalogPublicOrderResolver
/// BEFORE the one creation funnel — so eligibility, validator pricing,
/// snapshots and the idempotency fingerprint all see the resolved Guid
/// lines, unchanged. A code that does not resolve (stale menu, malformed
/// code) answers orders.price_changed on BOTH planes and creates nothing:
/// never a wrong-item order.
/// </summary>
public sealed class OrdersPublicOrderCodeTests : IDisposable
{
    private const string Token = "table-token-codes";
    private const string BurgerCode = "1-1.0";
    private const string LargeCode = "1-1.0/v0";
    private const string CheeseCode = "1-1.0/m0.0";
    private const string ColaCode = "1-1.0/m1.0";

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
    private readonly FakeCatalogPublicOrderResolver _publicResolver = new();
    private readonly Guid _tableId = Guid.NewGuid();

    public OrdersPublicOrderCodeTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings, _membership, _tableContexts, _publicResolver);

    /// <summary>Registers the scenario's burger (with its Large variant and
    /// cheese modifier) under the codes the public menu would have issued.</summary>
    private void RegisterCodes(OrdersScenario s)
        => _publicResolver.AddCode(BurgerCode, s.BurgerItemId, s.LargeVariantId, s.CheeseId);

    private static OrderLineRequest CodedLine(int quantity = 1) => new(
        Guid.Empty, null, Array.Empty<Guid>(), quantity, Notes: null,
        OrderCode: BurgerCode, VariantOrderCode: LargeCode,
        ModifierOrderCodes: new[] { CheeseCode });

    private static PublicOrderRequest CodedPublicRequest(string key, decimal? expectedTotal = null)
        => new(
            Lines: new[] { CodedLine(quantity: 2) },
            CustomerName: "Guest Customer",
            CustomerPhone: "03007654321",
            OrderType: OrderType.Takeaway,
            IdempotencyKey: OrdersSeed.PadKey(key),
            ExpectedTotal: expectedTotal ?? 1000m);

    [Fact]
    public async Task Website_order_placed_entirely_by_order_codes()
    {
        var s = Build();
        RegisterCodes(s);
        _validator.UnitPrices[s.BurgerItemId] = 730m;

        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, CodedPublicRequest("codes-web-1", expectedTotal: 1460m));

        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        // Resolution was asked against the placement's own tenant/store/branch,
        // with the codes (and only the codes) the customer sent.
        var ask = Assert.Single(_publicResolver.Requests);
        Assert.Equal(s.TenantId, ask.TenantId);
        Assert.Equal(s.StoreId, ask.StoreId);
        Assert.Equal(s.BranchId, ask.BranchId);
        var askedLine = Assert.Single(ask.Lines);
        Assert.Equal(BurgerCode, askedLine.ItemOrderCode);
        Assert.Equal(LargeCode, askedLine.VariantOrderCode);
        Assert.Equal(new[] { CheeseCode }, askedLine.ModifierOrderCodes);

        // The order that exists carries the RESOLVED Guids and their snapshots:
        // the variant name and the modifier name/delta come from the published
        // read, exactly as a Guid-addressed placement snapshots them.
        var page = await s.Service.ListOrdersAsync(new OrderListQuery());
        var summary = Assert.Single(page.Items);
        var detail = await s.Service.GetOrderAsync(summary.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        var item = Assert.Single(detail.Value!.Items);
        Assert.Equal(s.BurgerItemId, item.MenuItemId);
        Assert.Equal(s.LargeVariantId, item.VariantId);
        Assert.Equal("Large", item.VariantName);
        var modifier = Assert.Single(item.Modifiers);
        Assert.Equal(s.CheeseId, modifier.ModifierId);
        Assert.Equal("Extra Cheese", modifier.ModifierName);
        Assert.Equal(1460m, detail.Value.Total);
    }

    [Fact]
    public async Task Qr_dine_in_order_placed_entirely_by_order_codes()
    {
        var s = Build();
        RegisterCodes(s);
        var session = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Family", CustomerPhone: "03001234567"));
        Assert.True(session.IsSuccess, session.Failure?.Code);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);

        var placed = await s.Service.PlacePublicDineInOrderAsync(new PublicDineInOrderRequest(
            Token,
            Lines: new[] { CodedLine() },
            CustomerName: "Guest", CustomerPhone: "03007654321",
            IdempotencyKey: "codes-qr-1------", ExpectedTotal: 500m));

        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var detail = await s.Service.GetTableSessionAsync(session.Value!.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        var order = Assert.Single(detail.Value!.Bill.Orders);
        Assert.Equal(placed.Value!.OrderNumber, order.OrderNumber);
    }

    [Fact]
    public async Task A_stale_code_answers_price_changed_on_the_website_plane_and_creates_nothing()
    {
        var s = Build();
        RegisterCodes(s);
        _publicResolver.FailureCode = "catalog.order_code_stale";

        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, CodedPublicRequest("codes-web-stale"));

        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.price_changed", placed.Failure!.Code);
        Assert.Equal(409, placed.Failure.HttpStatus);
        Assert.Equal(0, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task A_stale_code_on_the_qr_plane_passes_through_as_price_changed_not_not_found()
    {
        var s = Build();
        RegisterCodes(s);
        _publicResolver.FailureCode = "catalog.order_code_stale";
        var session = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Family", CustomerPhone: "03001234567"));
        Assert.True(session.IsSuccess, session.Failure?.Code);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);

        var placed = await s.Service.PlacePublicDineInOrderAsync(new PublicDineInOrderRequest(
            Token,
            Lines: new[] { CodedLine() },
            CustomerName: "Guest", CustomerPhone: "03007654321",
            IdempotencyKey: "codes-qr-stale--", ExpectedTotal: 500m));

        // price_changed is not an existence signal, so the QR plane passes it
        // through instead of collapsing it to orders.not_found.
        Assert.False(placed.IsSuccess);
        Assert.Equal("orders.price_changed", placed.Failure!.Code);
        var detail = await s.Service.GetTableSessionAsync(session.Value!.Id);
        Assert.Empty(detail.Value!.Bill.Orders);
    }

    [Fact]
    public async Task Guid_addressed_public_lines_never_touch_the_resolver()
    {
        var s = Build();
        _validator.UnitPrices[s.BurgerItemId] = 790m;

        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, OrdersSeed.PublicRequest(s, "codes-guid-1", expectedTotal: 1580m));

        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        Assert.Empty(_publicResolver.Requests);
    }

    [Fact]
    public async Task Mixed_guid_and_code_lines_place_as_one_order()
    {
        var s = Build();
        RegisterCodes(s);
        _validator.UnitPrices[s.BurgerItemId] = 730m;
        _validator.UnitPrices[s.FriesItemId] = 200m;

        var request = new PublicOrderRequest(
            Lines: new OrderLineRequest[]
            {
                new(s.FriesItemId, null, Array.Empty<Guid>(), 1),
                CodedLine()
            },
            CustomerName: "Guest Customer",
            CustomerPhone: "03007654321",
            OrderType: OrderType.Takeaway,
            IdempotencyKey: "codes-mixed-1---", ExpectedTotal: 930m);

        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode, request);

        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var page = await s.Service.ListOrdersAsync(new OrderListQuery());
        var detail = await s.Service.GetOrderAsync(Assert.Single(page.Items).Id);
        Assert.Equal(2, detail.Value!.Items.Count);
        Assert.Contains(detail.Value.Items, i => i.MenuItemId == s.FriesItemId);
        Assert.Contains(detail.Value.Items, i => i.MenuItemId == s.BurgerItemId);
    }
}
