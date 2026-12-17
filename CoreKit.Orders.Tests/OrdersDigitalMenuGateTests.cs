using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// S-5 (Store redesign review): a plan without store.digital_menu hides the
/// public menu ("order by phone"), so anonymous placement — website deep
/// link and table-QR alike — must refuse with the identical not-found,
/// while staff placement stays unaffected.
/// </summary>
public sealed class OrdersDigitalMenuGateTests : IDisposable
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

    public OrdersDigitalMenuGateTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings, _membership, _tableContexts);

    [Fact]
    public async Task Public_placement_without_digital_menu_is_the_generic_not_found()
    {
        var s = Build();
        _lookup.AddStore(s.TenantId, s.StoreId, OrdersSeed.Slug, "Al Noor", digitalMenuEnabled: false);

        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "dm-1"));

        Assert.False(placed.IsSuccess);
        Assert.Equal(404, placed.Failure!.HttpStatus);
        Assert.Equal(0, await _db.Orders.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Staff_placement_without_digital_menu_still_works()
    {
        var s = Build();
        _lookup.AddStore(s.TenantId, s.StoreId, OrdersSeed.Slug, "Al Noor", digitalMenuEnabled: false);

        var placed = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "dm-2"));

        Assert.True(placed.IsSuccess, placed.Failure?.Code);
    }

    [Fact]
    public async Task Table_qr_placement_without_digital_menu_is_the_generic_not_found()
    {
        var s = Build();
        var tableId = Guid.NewGuid();
        var session = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, tableId, CustomerName: "Family", CustomerPhone: "03001112223"));
        Assert.True(session.IsSuccess, session.Failure?.Code);
        _tableContexts.AddTable("dm-token", s.TenantId, s.StoreId, s.BranchId, tableId,
            digitalMenuEnabled: false);

        var placed = await s.Service.PlacePublicDineInOrderAsync(new PublicDineInOrderRequest("dm-token",
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Guest", CustomerPhone: "03007654321",
            IdempotencyKey: "dm-3------------", ExpectedTotal: 500m));

        Assert.False(placed.IsSuccess);
        Assert.Equal(404, placed.Failure!.HttpStatus);
    }
}
