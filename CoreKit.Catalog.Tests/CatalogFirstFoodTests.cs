using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Catalog.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// OB-08 idempotent first-food composite: ensure group + create product +
/// place it in one save under a client idempotency key. Replay returns the
/// same ids and creates nothing; same key + different details conflicts;
/// an existing group of that name is reused (and turned back on); the
/// digital-menu entitlement and catalog.manage gates apply unchanged.
/// </summary>
public sealed class CatalogFirstFoodTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();
    private readonly FakeEntitlementReader _entitlements = new();

    public CatalogFirstFoodTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _tenant.Id = Guid.NewGuid();
        _stores.AddStore(_tenant.Id!.Value);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service(bool allowAll = true) => new(
        _db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
        new FakeCatalogPermissionChecker(allowAll: allowAll), _tenantStatus,
        branches: _stores, entitlements: _entitlements);

    private static CreateCatalogFirstFoodRequest Request(
        string key = "attempt-1", string section = "Burgers", string product = "Chicken Burger",
        decimal? price = 450m) => new(key, section, product, "Grilled", price);

    [Fact]
    public async Task First_food_creates_group_product_and_placement_together()
    {
        var result = await Service().CreateFirstFoodAsync(Request());
        Assert.True(result.IsSuccess, result.Failure?.Message);
        var dto = result.Value!;
        Assert.False(dto.Replayed);
        Assert.Equal("Burgers", dto.Section.Name);
        Assert.Equal("Chicken Burger", dto.Product.Name);
        Assert.Equal(450m, dto.Product.BasePrice);
        Assert.Equal(dto.Section.Id, dto.Item.SectionId);
        Assert.Equal(dto.Product.Id, dto.Item.ProductId);
        Assert.Equal(450m, dto.Item.ResolvedPrice);
        Assert.Equal(1, await _db.Products.IgnoreQueryFilters().CountAsync());
        Assert.Equal(1, await _db.MenuSections.CountAsync());
        Assert.Equal(1, await _db.MenuItems.CountAsync());
    }

    [Fact]
    public async Task Replay_with_the_same_key_returns_the_same_ids_and_creates_nothing()
    {
        var first = await Service().CreateFirstFoodAsync(Request());
        Assert.True(first.IsSuccess, first.Failure?.Message);

        // Double-tap / reload / lost response: the identical retry.
        var replay = await Service().CreateFirstFoodAsync(Request());
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        Assert.True(replay.Value!.Replayed);
        Assert.Equal(first.Value!.Product.Id, replay.Value.Product.Id);
        Assert.Equal(first.Value.Section.Id, replay.Value.Section.Id);
        Assert.Equal(first.Value.Item.Id, replay.Value.Item.Id);
        Assert.Equal(1, await _db.Products.IgnoreQueryFilters().CountAsync());
        Assert.Equal(1, await _db.MenuSections.CountAsync());
        Assert.Equal(1, await _db.MenuItems.CountAsync());
    }

    [Fact]
    public async Task Same_key_with_different_details_conflicts_and_creates_nothing()
    {
        Assert.True((await Service().CreateFirstFoodAsync(Request())).IsSuccess);

        var changed = await Service().CreateFirstFoodAsync(Request(price: 500m));
        Assert.False(changed.IsSuccess);
        Assert.Equal("catalog.idempotency_conflict", changed.Failure!.Code);
        Assert.Equal(409, changed.Failure.HttpStatus);
        Assert.Equal(1, await _db.Products.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Different_key_may_create_a_second_food_of_the_same_name()
    {
        Assert.True((await Service().CreateFirstFoodAsync(Request())).IsSuccess);
        var second = await Service().CreateFirstFoodAsync(Request(key: "attempt-2"));
        Assert.True(second.IsSuccess, second.Failure?.Message);
        Assert.False(second.Value!.Replayed);
        // Product name uniqueness is not introduced; the group is reused.
        Assert.Equal(2, await _db.Products.IgnoreQueryFilters().CountAsync());
        Assert.Equal(1, await _db.MenuSections.CountAsync());
        Assert.Equal(2, await _db.MenuItems.CountAsync());
    }

    [Fact]
    public async Task Existing_group_is_reused_case_insensitively_and_turned_back_on()
    {
        var menu = await Service().GetDefaultMenuAsync();
        var section = await Service().CreateSectionAsync(
            menu.Value!.Id, new CreateCatalogMenuSectionRequest("burgers"));
        Assert.True(section.IsSuccess, section.Failure?.Message);
        Assert.True((await Service().DeactivateSectionAsync(menu.Value.Id, section.Value!.Id)).IsSuccess);

        var result = await Service().CreateFirstFoodAsync(Request(section: "Burgers"));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(section.Value.Id, result.Value!.Section.Id);
        Assert.True(result.Value.Section.IsActive);
        Assert.Equal(1, await _db.MenuSections.CountAsync());
    }

    [Fact]
    public async Task Retry_repairs_a_removed_placement_instead_of_duplicating_the_food()
    {
        var first = await Service().CreateFirstFoodAsync(Request());
        Assert.True(first.IsSuccess, first.Failure?.Message);
        Assert.True((await Service().RemoveMenuItemAsync(
            first.Value!.MenuId, first.Value.Item.Id)).IsSuccess);

        var retry = await Service().CreateFirstFoodAsync(Request());
        Assert.True(retry.IsSuccess, retry.Failure?.Message);
        Assert.True(retry.Value!.Replayed);
        Assert.Equal(first.Value.Product.Id, retry.Value.Product.Id);
        Assert.Equal(first.Value.Section.Id, retry.Value.Item.SectionId);
        Assert.Equal(1, await _db.Products.IgnoreQueryFilters().CountAsync());
        Assert.Equal(1, await _db.MenuItems.CountAsync());
    }

    [Fact]
    public async Task Validation_and_gates_refuse_before_anything_is_created()
    {
        var noKey = await Service().CreateFirstFoodAsync(Request(key: " "));
        Assert.False(noKey.IsSuccess);
        Assert.Equal("catalog.validation", noKey.Failure!.Code);

        var noGroup = await Service().CreateFirstFoodAsync(Request(section: " "));
        Assert.False(noGroup.IsSuccess);
        Assert.Equal("catalog.validation", noGroup.Failure!.Code);

        var badPrice = await Service().CreateFirstFoodAsync(Request(price: -1m));
        Assert.False(badPrice.IsSuccess);
        Assert.Equal("catalog.validation", badPrice.Failure!.Code);

        _entitlements.Granted = false;
        var noPlan = await Service().CreateFirstFoodAsync(Request());
        Assert.False(noPlan.IsSuccess);
        Assert.Equal("catalog.entitlement_not_configured", noPlan.Failure!.Code);
        _entitlements.Granted = true;

        var noPermission = await Service(allowAll: false).CreateFirstFoodAsync(Request());
        Assert.False(noPermission.IsSuccess);
        Assert.Equal("catalog.forbidden", noPermission.Failure!.Code);

        Assert.Equal(0, await _db.Products.IgnoreQueryFilters().CountAsync());
        Assert.Equal(0, await _db.MenuItems.CountAsync());
    }

    [Fact]
    public async Task Same_key_in_another_tenant_is_a_different_food()
    {
        var first = await Service().CreateFirstFoodAsync(Request());
        Assert.True(first.IsSuccess, first.Failure?.Message);

        _tenant.Id = Guid.NewGuid();
        _stores.AddStore(_tenant.Id!.Value);
        var other = await Service().CreateFirstFoodAsync(Request());
        Assert.True(other.IsSuccess, other.Failure?.Message);
        Assert.False(other.Value!.Replayed);
        Assert.NotEqual(first.Value!.Product.Id, other.Value.Product.Id);
        Assert.Equal(2, await _db.Products.IgnoreQueryFilters().CountAsync());
    }
}
