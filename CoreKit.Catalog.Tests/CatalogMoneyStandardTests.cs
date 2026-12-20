using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// THE MONEY STANDARD (D-100): a money value is valid iff it lies in
/// [0, 9999999999999999.99] AND carries at most two decimal places. The range
/// leg predates this round; the SCALE leg is the class defect it closes —
/// numeric(18,2) storage silently ROUNDS extra precision (10.999 would be
/// stored as 11.00 with no error), so the stored price differed from the one
/// entered. These facts pin rejection — never rounding — at the module's
/// money entry points, each through its own public operation.
/// COMPILE-VERIFIED ONLY in the authoring sandbox — the first executed
/// verdict is CI (the standing project caveat).
/// </summary>
public sealed class CatalogMoneyStandardTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogMoneyStandardTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service(ICatalogPermissionChecker? checker)
    {
        var accessor = new TestHttpContextAccessor(_actor);
        return new CatalogService(_db, _tenant, accessor, _time, _stores, checker, _tenantStatus,
            branches: _stores, entitlements: new FakeEntitlementReader());
    }

    private static FakeCatalogPermissionChecker AllowAll => new(allowAll: true);

    private async Task<CatalogProductDto> CreateProductAsync(Guid tenantId, decimal? basePrice = 450m)
    {
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        var result = await CatalogSeed.CreateProductAsync(Service(AllowAll),
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: basePrice));
        Assert.True(result.IsSuccess);
        return result.Value!;
    }

    [Fact]
    public async Task Product_create_rejects_a_base_price_with_more_than_two_decimal_places()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        var service = Service(AllowAll);

        var scaled = await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Fries", BasePrice: 10.999m));

        Assert.False(scaled.IsSuccess);
        Assert.Equal("catalog.validation", scaled.Failure!.Code);
        Assert.Equal("The base price must have at most two decimal places.", scaled.Failure.Message);
        Assert.Equal(0, await _db.Products.IgnoreQueryFilters().CountAsync());

        // Two decimal places — and the boundary values around the rule — are
        // untouched: exactly what was valid before the standard stays valid.
        var twoPlaces = await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Fries", BasePrice: 10.99m));
        Assert.True(twoPlaces.IsSuccess);
        Assert.Equal(10.99m, twoPlaces.Value!.BasePrice);
        var maximum = await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Feast", BasePrice: 9_999_999_999_999_999.99m));
        Assert.True(maximum.IsSuccess);
    }

    [Fact]
    public async Task Product_update_rejects_a_base_price_with_more_than_two_decimal_places()
    {
        // The update path routes through the same shared validator as create
        // (ValidateProduct -> ValidateMoney): an over-scale replacement price
        // is rejected and the stored price is untouched.
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        var service = Service(AllowAll);

        var scaled = await service.UpdateProductAsync(product.Id,
            new UpdateCatalogProductRequest("Chicken Burger", null, null, 10.999m, null));

        Assert.False(scaled.IsSuccess);
        Assert.Equal("catalog.validation", scaled.Failure!.Code);
        Assert.Equal("The base price must have at most two decimal places.", scaled.Failure.Message);
        var stored = await _db.Products.IgnoreQueryFilters().SingleAsync(x => x.Id == product.Id);
        Assert.Equal(450m, stored.BasePrice);
    }

    [Fact]
    public async Task Menu_item_rejects_a_price_with_more_than_two_decimal_places()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        var service = Service(AllowAll);
        var menu = (await service.GetDefaultMenuAsync()).Value!;

        var scaled = await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(product.Id, Price: 250.505m));

        Assert.False(scaled.IsSuccess);
        Assert.Equal("catalog.validation", scaled.Failure!.Code);
        Assert.Equal("The price must have at most two decimal places.", scaled.Failure.Message);
    }

    [Fact]
    public async Task Variant_create_rejects_a_price_with_more_than_two_decimal_places()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        var service = Service(AllowAll);

        var scaled = await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Large", Price: 600.001m));

        Assert.False(scaled.IsSuccess);
        Assert.Equal("catalog.validation", scaled.Failure!.Code);
        Assert.Equal("The price must have at most two decimal places.", scaled.Failure.Message);
        Assert.Equal(0, await _db.ProductVariants.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Branch_override_rejects_a_price_with_more_than_two_decimal_places()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        var store = _stores.AddStore(tenantId);
        var branch = _stores.AddBranch(tenantId, store.StoreId);
        var service = Service(AllowAll);
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var item = (await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(product.Id))).Value!;

        var scaled = await service.SetBranchOverrideAsync(menu.Id, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(500.005m));

        Assert.False(scaled.IsSuccess);
        Assert.Equal("catalog.validation", scaled.Failure!.Code);
        Assert.Equal("The override price must have at most two decimal places.", scaled.Failure.Message);
        Assert.Equal(0, await _db.BranchItemOverrides.IgnoreQueryFilters().CountAsync());
    }
}
