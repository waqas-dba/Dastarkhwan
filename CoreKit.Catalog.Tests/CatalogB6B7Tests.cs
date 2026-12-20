using System.Text;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// B6/B7 (2026-12-11): sized-food display price == charged price (branch
/// override price leg refused for sized items, display = lowest size),
/// export carries the product description, and the staff published-menu
/// read (branch-resolved, permission-true for order-takers).
/// </summary>
public sealed class CatalogB6B7Tests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogB6B7Tests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service(ICatalogPermissionChecker checker)
        => new(_db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores, checker,
            _tenantStatus, branches: _stores, entitlements: new FakeEntitlementReader());

    private static FakeCatalogPermissionChecker AllowAll => new(allowAll: true);

    private async Task<(StoreBranchSummary Branch, CatalogMenuDto Menu,
        CatalogProductDto Sized, CatalogMenuItemDto SizedItem,
        CatalogProductDto Plain, CatalogMenuItemDto PlainItem)> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        var branch = _stores.AddBranch(tenantId, store.StoreId);
        var service = Service(AllowAll);
        var sized = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Pizza", Description: "Wood-fired, hand-tossed", BasePrice: 900m))).Value!;
        await service.CreateVariantAsync(sized.Id, new CreateCatalogVariantRequest("Small", Price: 700m));
        await service.CreateVariantAsync(sized.Id, new CreateCatalogVariantRequest("Large", Price: 1200m));
        var plain = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Fries", Description: "Crispy potato fries", BasePrice: 250m))).Value!;
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var sizedItem = (await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(sized.Id))).Value!;
        var plainItem = (await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(plain.Id))).Value!;
        return (branch, menu, sized, sizedItem, plain, plainItem);
    }

    [Fact]
    public void Display_price_for_sized_items_is_the_lowest_size_never_the_override_or_base()
    {
        // Sized: override (500) and base (900) are never charged — the size is.
        Assert.Equal(700m, CatalogPricing.ResolveDisplayPrice(500m, null, 900m, new[] { 700m, 1200m }));
        // Unsized: branch override still outranks item and base.
        Assert.Equal(500m, CatalogPricing.ResolveDisplayPrice(500m, 475m, 450m, Array.Empty<decimal>()));
        Assert.Equal(450m, CatalogPricing.ResolveDisplayPrice(null, null, 450m, Array.Empty<decimal>()));
        Assert.Null(CatalogPricing.ResolveDisplayPrice(null, null, null, Array.Empty<decimal>()));
    }

    [Fact]
    public async Task Branch_override_price_is_refused_for_sized_items_but_availability_still_sets()
    {
        var (branch, _, _, sizedItem, _, plainItem) = await SetupAsync();
        var service = Service(AllowAll);

        var refused = await service.SetBranchOverrideAsync(
            sizedItem.MenuId, sizedItem.Id, branch.BranchId, new SetCatalogBranchOverrideRequest(500m));
        Assert.False(refused.IsSuccess);
        Assert.Equal("catalog.validation", refused.Failure!.Code);
        Assert.Contains("sizes", refused.Failure.Message);

        var availability = await service.SetBranchOverrideAsync(
            sizedItem.MenuId, sizedItem.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(null, IsAvailable: false));
        Assert.True(availability.IsSuccess, availability.Failure?.Code);
        Assert.Null(availability.Value!.Price);
        Assert.False(availability.Value.IsAvailable);

        // Unsized items keep the branch price leg.
        var plain = await service.SetBranchOverrideAsync(
            plainItem.MenuId, plainItem.Id, branch.BranchId, new SetCatalogBranchOverrideRequest(300m));
        Assert.True(plain.IsSuccess, plain.Failure?.Code);
        Assert.Equal(300m, plain.Value!.Price);
    }

    [Fact]
    public async Task Bulk_branch_price_refuses_a_batch_naming_a_sized_item()
    {
        var (branch, menu, _, sizedItem, _, plainItem) = await SetupAsync();
        var result = await Service(AllowAll).BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { plainItem.Id, sizedItem.Id }, BulkPriceTarget.BranchOverridePrice,
            BulkPriceMode.SetFixed, 300m, branch.BranchId));
        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.validation", result.Failure!.Code);
        Assert.Contains(sizedItem.Id, result.Failure.OffendingIds!);
    }

    [Fact]
    public async Task Export_carries_product_description_and_size_prices()
    {
        await SetupAsync();
        var exported = await Service(AllowAll).ExportMenuCsvAsync(null);
        Assert.True(exported.IsSuccess, exported.Failure?.Code);
        var csv = Encoding.UTF8.GetString(exported.Value!.Content);
        // The placement has no description override — the product's own
        // description must ride the export (the round-trip loss).
        Assert.Contains("Wood-fired, hand-tossed", csv);
        Assert.Contains("Crispy potato fries", csv);
        // Size prices ride their own columns (700/1200); the Price leg
        // round-trips the base leg (900) faithfully.
        Assert.Contains("700", csv);
        Assert.Contains("1200", csv);
    }

    [Fact]
    public async Task Staff_published_menu_is_branch_resolved_and_permission_true()
    {
        var (branch, menu, _, sizedItem, _, plainItem) = await SetupAsync();
        var service = Service(AllowAll);
        await service.SetBranchOverrideAsync(plainItem.MenuId, plainItem.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(300m));
        await service.SetBranchOverrideAsync(sizedItem.MenuId, sizedItem.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(null, IsAvailable: false));
        var published = await service.PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess, published.Failure?.Code);

        // A draft edit after publish must not leak into the staff read.
        await service.UpdateProductAsync(plainItem.ProductId, new UpdateCatalogProductRequest("Fries", "Crispy potato fries", null, 999m, "PKR"));

        // orders.create alone (cashier/waiter) may read it.
        var cashier = Service(new FakeCatalogPermissionChecker(allowed: new[] { "orders.create" }));
        var read = await cashier.GetStaffPublishedMenuAsync(branch.BranchId);
        Assert.True(read.IsSuccess, read.Failure?.Code);
        Assert.Equal(1, read.Value!.PublishedVersion);
        var items = read.Value.Sections.SelectMany(s => s.Items).ToArray();
        var pizza = Assert.Single(items, i => i.Name == "Pizza");
        Assert.Equal(900m, pizza.Price);            // base leg, nothing folded in
        Assert.Equal(700m, pizza.DisplayPrice);     // lowest size == charged leg
        Assert.False(pizza.IsAvailable);            // branch availability composed
        Assert.Equal(new[] { 700m, 1200m }, pizza.Variants.Select(v => v.Price).OrderBy(p => p).ToArray());
        var fries = Assert.Single(items, i => i.Name == "Fries");
        Assert.Equal(300m, fries.Price);            // branch override, not draft 999
        Assert.Equal(300m, fries.DisplayPrice);
        Assert.True(fries.IsAvailable);

        // No relevant permission: forbidden, nothing leaks.
        var denied = await Service(new FakeCatalogPermissionChecker())
            .GetStaffPublishedMenuAsync(branch.BranchId);
        Assert.False(denied.IsSuccess);
        Assert.Equal("catalog.forbidden", denied.Failure!.Code);
    }

    [Fact]
    public async Task Staff_published_menu_without_a_publish_names_the_state()
    {
        var (branch, _, _, _, _, _) = await SetupAsync();
        var read = await Service(AllowAll).GetStaffPublishedMenuAsync(branch.BranchId);
        Assert.False(read.IsSuccess);
        Assert.Equal("catalog.menu_not_published", read.Failure!.Code);
    }
}
