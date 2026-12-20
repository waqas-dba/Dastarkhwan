using System.Text;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Owner rule 2026-12-16: "without category do not create/add a food
/// product". Creating a food requires a group and places it there in the
/// same save (F-01); adding a food to a menu requires a group; a grouped food
/// cannot be moved to no group; a food already without a group (legacy,
/// e.g. after a category delete) stays editable; an import row must
/// name its group.
/// </summary>
public sealed class CatalogGroupRequiredTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 16, 11, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogGroupRequiredTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _tenant.Id = Guid.NewGuid();
        _stores.AddStore(_tenant.Id!.Value);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service() => new(_db, _tenant, new TestHttpContextAccessor(_actor),
        _time, _stores, new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus,
        entitlements: new FakeEntitlementReader());

    private async Task<(CatalogService Service, Guid MenuId, Guid ProductId)> SetupAsync()
    {
        var service = Service();
        // Legacy unplaced food, seeded directly: since F-01 a service
        // create categorises atomically, so the pre-rule state these
        // placement tests start from can only be seeded.
        var product = new CatalogProduct
        {
            Id = Guid.NewGuid(), TenantId = _tenant.Id!.Value,
            StoreId = _stores.AddStore(_tenant.Id.Value).StoreId,
            Name = "Chicken Burger", BasePrice = 450m, Currency = "PKR",
            IsActive = true, CreatedAtUtc = _time.Now.UtcDateTime, CreatedBy = _actor
        };
        _db.Products.Add(product);
        await _db.SaveChangesAsync();
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        return (service, menu.Id, product.Id);
    }

    [Fact]
    public async Task Add_item_without_a_group_is_refused()
    {
        var (service, menuId, productId) = await SetupAsync();

        var result = await service.AddMenuItemAsync(menuId,
            new CreateCatalogMenuItemRequest(productId));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.validation", result.Failure!.Code);
        Assert.Equal("Pick a group for this food, or make a new group.", result.Failure.Message);
    }

    [Fact]
    public async Task Grouped_food_cannot_be_moved_to_no_group()
    {
        var (service, menuId, productId) = await SetupAsync();
        var item = (await CatalogSeed.AddItemAsync(service, menuId,
            new CreateCatalogMenuItemRequest(productId))).Value!;
        Assert.NotNull(item.SectionId);

        var result = await service.UpdateMenuItemAsync(menuId, item.Id,
            new UpdateCatalogMenuItemRequest(null, null, null, item.DisplayOrder,
                true, true, true, true, true));

        Assert.False(result.IsSuccess);
        Assert.Equal("Pick a group for this food, or make a new group.", result.Failure!.Message);
    }

    [Fact]
    public async Task Legacy_food_without_a_group_stays_editable()
    {
        var (service, menuId, productId) = await SetupAsync();
        var row = new CatalogMenuItem
        {
            Id = Guid.NewGuid(), MenuId = menuId, SectionId = null, ProductId = productId,
            Price = 400m, CreatedAtUtc = _time.Now.UtcDateTime, CreatedBy = _actor
        };
        _db.MenuItems.Add(row);
        await _db.SaveChangesAsync();

        var result = await service.UpdateMenuItemAsync(menuId, row.Id,
            new UpdateCatalogMenuItemRequest(null, 425m, null, 0, true, true, true, true, true));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(425m, result.Value!.Price);
        Assert.Null(result.Value.SectionId);
    }

    [Fact]
    public async Task Import_row_without_a_group_is_a_row_error()
    {
        var (service, _, _) = await SetupAsync();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("name,price\nFries,100\n"));

        var staged = await service.StageImportAsync(stream, "menu.csv");

        Assert.True(staged.IsSuccess, staged.Failure?.Message);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.Equal("The group is missing. Write a group for this food.", row.Error);
    }

    [Fact]
    public async Task Reorder_cannot_unsection_a_grouped_food_but_legacy_unsectioned_reorders()
    {
        var (service, menuId, productId) = await SetupAsync();
        var item = (await CatalogSeed.AddItemAsync(service, menuId,
            new CreateCatalogMenuItemRequest(productId))).Value!;
        var sectionId = item.SectionId!.Value;

        // FA-BE-02: grouped -> sectionId:null via reorder is refused with
        // the update path's message, and nothing moves.
        var refused = await service.ReorderMenuAsync(menuId, new ReorderCatalogMenuRequest(
            new[] { sectionId },
            new[]
            {
                new ReorderCatalogMenuSectionItems(sectionId, Array.Empty<Guid>()),
                new ReorderCatalogMenuSectionItems(null, new[] { item.Id }),
            }));
        Assert.False(refused.IsSuccess);
        Assert.Equal("catalog.validation", refused.Failure!.Code);
        Assert.Equal("Pick a group for this food, or make a new group.", refused.Failure.Message);
        var detail = (await service.GetMenuAsync(menuId)).Value!;
        Assert.Equal(sectionId, Assert.Single(detail.Items).SectionId);

        // Pure reorder inside the group still works.
        var pure = await service.ReorderMenuAsync(menuId, new ReorderCatalogMenuRequest(
            new[] { sectionId },
            new[] { new ReorderCatalogMenuSectionItems(sectionId, new[] { item.Id }) }));
        Assert.True(pure.IsSuccess, pure.Failure?.Message);
    }

    [Fact]
    public async Task Reorder_legacy_unsectioned_food_staying_unsectioned_is_allowed()
    {
        var (service, menuId, productId) = await SetupAsync();
        var row = new CatalogMenuItem
        {
            Id = Guid.NewGuid(), MenuId = menuId, SectionId = null, ProductId = productId,
            Price = 400m, DisplayOrder = 5, CreatedAtUtc = _time.Now.UtcDateTime, CreatedBy = _actor
        };
        _db.MenuItems.Add(row);
        await _db.SaveChangesAsync();
        var detail = (await service.GetMenuAsync(menuId)).Value!;
        var sectionIds = detail.Sections.Select(s => s.Id).ToArray();
        var entries = sectionIds
            .Select(id => new ReorderCatalogMenuSectionItems(id, Array.Empty<Guid>()))
            .Append(new ReorderCatalogMenuSectionItems(null, new[] { row.Id })).ToArray();

        var result = await service.ReorderMenuAsync(menuId,
            new ReorderCatalogMenuRequest(sectionIds, entries));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Null(Assert.Single(result.Value!.Items).SectionId);
    }

    // ------------------------------------------------------------------
    // F-01: direct create (POST /catalog/products) is category-mandatory
    // ------------------------------------------------------------------

    [Fact]
    public async Task Create_without_a_group_is_refused_and_nothing_is_created()
    {
        var service = Service();

        var result = await service.CreateProductAsync(
            new CreateCatalogProductRequest("Fries", BasePrice: 100m));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.validation", result.Failure!.Code);
        Assert.Equal("Pick a group for this food, or make a new group.", result.Failure.Message);
        var listed = await service.ListProductsAsync(1, 50, null);
        Assert.True(listed.IsSuccess, listed.Failure?.Message);
        Assert.Equal(0, listed.Value!.TotalCount);
    }

    [Fact]
    public async Task Create_with_a_group_succeeds_and_is_placed_in_it()
    {
        var service = Service();
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var section = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Sides"))).Value!;

        var result = await service.CreateProductAsync(
            new CreateCatalogProductRequest("Fries", BasePrice: 100m, SectionId: section.Id));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        var detail = (await service.GetMenuAsync(menu.Id)).Value!;
        var item = Assert.Single(detail.Items);
        Assert.Equal(result.Value!.Id, item.ProductId);
        Assert.Equal(section.Id, item.SectionId);
    }

    [Fact]
    public async Task Create_with_a_missing_group_is_not_found()
    {
        var service = Service();

        var result = await service.CreateProductAsync(
            new CreateCatalogProductRequest("Fries", BasePrice: 100m, SectionId: Guid.NewGuid()));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Deal_create_without_a_group_is_refused()
    {
        var (service, _, productId) = await SetupAsync();

        var result = await service.CreateProductAsync(new CreateCatalogProductRequest(
            "Family Deal", BasePrice: 999m, IsDeal: true,
            DealComponents: new[] { new CatalogDealComponentRequest(productId, 2) }));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.validation", result.Failure!.Code);
        Assert.Equal("Pick a group for this food, or make a new group.", result.Failure.Message);
    }

    [Fact]
    public async Task Legacy_unsectioned_product_stays_editable_and_can_be_regrouped()
    {
        var (service, menuId, productId) = await SetupAsync();
        // Rewind to the legacy state: no grouped placement, one
        // unsectioned placement (e.g. after a category delete).
        var grouped = await _db.MenuItems.Where(x => x.ProductId == productId).ToListAsync();
        _db.MenuItems.RemoveRange(grouped);
        var legacy = new CatalogMenuItem
        {
            Id = Guid.NewGuid(), MenuId = menuId, SectionId = null, ProductId = productId,
            Price = 400m, CreatedAtUtc = _time.Now.UtcDateTime, CreatedBy = _actor
        };
        _db.MenuItems.Add(legacy);
        await _db.SaveChangesAsync();

        // Editing the food itself (name/price) is never trapped.
        var edited = await service.UpdateProductAsync(productId,
            new UpdateCatalogProductRequest("Chicken Burger Deluxe", null, null, 475m, "PKR"));
        Assert.True(edited.IsSuccess, edited.Failure?.Message);
        Assert.Equal(475m, edited.Value!.BasePrice);

        // And regrouping it works.
        var section = (await service.CreateSectionAsync(menuId,
            new CreateCatalogMenuSectionRequest("Burgers"))).Value!;
        var regrouped = await service.UpdateMenuItemAsync(menuId, legacy.Id,
            new UpdateCatalogMenuItemRequest(section.Id, 475m, null, 0,
                true, true, true, true, true));
        Assert.True(regrouped.IsSuccess, regrouped.Failure?.Message);
        Assert.Equal(section.Id, regrouped.Value!.SectionId);
    }

    [Fact]
    public async Task Copy_of_an_uncategorised_food_is_refused_grouped_copy_keeps_its_group()
    {
        var (service, menuId, productId) = await SetupAsync();
        var placed = await CatalogSeed.AddItemAsync(service, menuId,
            new CreateCatalogMenuItemRequest(productId));
        Assert.True(placed.IsSuccess, placed.Failure?.Message);

        // Grouped source: the copy lands in the same group.
        var copy = await service.CopyProductAsync(productId);
        Assert.True(copy.IsSuccess, copy.Failure?.Message);
        var detail = (await service.GetMenuAsync(menuId)).Value!;
        var copyItem = Assert.Single(detail.Items, x => x.ProductId == copy.Value!.Product.Id);
        Assert.NotNull(copyItem.SectionId);

        // Legacy uncategorised source: refused, no new food minted.
        var grouped = await _db.MenuItems.Where(x => x.ProductId == productId).ToListAsync();
        _db.MenuItems.RemoveRange(grouped);
        await _db.SaveChangesAsync();
        var refused = await service.CopyProductAsync(productId);
        Assert.False(refused.IsSuccess);
        Assert.Equal("catalog.validation", refused.Failure!.Code);
        Assert.Equal("Put this food in a group first, then copy it.", refused.Failure.Message);
    }

    [Fact]
    public async Task Copy_of_a_mixed_placement_food_keeps_only_the_grouped_placement()
    {
        var (service, menuId, productId) = await SetupAsync();
        var placed = await CatalogSeed.AddItemAsync(service, menuId,
            new CreateCatalogMenuItemRequest(productId));
        Assert.True(placed.IsSuccess, placed.Failure?.Message);
        Assert.NotNull(placed.Value!.SectionId);

        // The same food also sits UNSECTIONED on a second editable menu
        // (legacy placement). The copy guard passes on the grouped
        // placement; the ungrouped one must not be recreated.
        var secondMenu = (await service.CreateMenuAsync(
            new CreateCatalogMenuRequest("Dinner"))).Value!;
        _db.MenuItems.Add(new CatalogMenuItem
        {
            Id = Guid.NewGuid(), MenuId = secondMenu.Id, SectionId = null,
            ProductId = productId, Price = 400m,
            CreatedAtUtc = _time.Now.UtcDateTime, CreatedBy = _actor
        });
        await _db.SaveChangesAsync();

        var copy = await service.CopyProductAsync(productId);
        Assert.True(copy.IsSuccess, copy.Failure?.Message);

        var copyPlacements = await _db.MenuItems.AsNoTracking()
            .Where(x => x.ProductId == copy.Value!.Product.Id).ToListAsync();
        var only = Assert.Single(copyPlacements);
        Assert.Equal(menuId, only.MenuId);
        Assert.Equal(placed.Value.SectionId, only.SectionId);
        Assert.DoesNotContain(copyPlacements, x => x.SectionId is null);
        // The source keeps both of its placements, untouched.
        Assert.Equal(2, await _db.MenuItems.CountAsync(x => x.ProductId == productId));
    }

    [Fact]
    public async Task Menu_copy_skips_legacy_unsectioned_items_keeps_grouped_ones()
    {
        var (service, menuId, productId) = await SetupAsync();
        var placed = await CatalogSeed.AddItemAsync(service, menuId,
            new CreateCatalogMenuItemRequest(productId));
        Assert.True(placed.IsSuccess, placed.Failure?.Message);

        // A second, legacy food sits unsectioned on the same menu.
        var storeId = (await _db.Products.AsNoTracking()
            .SingleAsync(x => x.Id == productId)).StoreId;
        var legacyProduct = new CatalogProduct
        {
            Id = Guid.NewGuid(), TenantId = _tenant.Id!.Value, StoreId = storeId,
            Name = "Old Fries", BasePrice = 100m, Currency = "PKR",
            IsActive = true, CreatedAtUtc = _time.Now.UtcDateTime, CreatedBy = _actor
        };
        _db.Products.Add(legacyProduct);
        _db.MenuItems.Add(new CatalogMenuItem
        {
            Id = Guid.NewGuid(), MenuId = menuId, SectionId = null,
            ProductId = legacyProduct.Id, Price = 100m,
            CreatedAtUtc = _time.Now.UtcDateTime, CreatedBy = _actor
        });
        await _db.SaveChangesAsync();

        var copy = await service.CopyMenuAsync(menuId);
        Assert.True(copy.IsSuccess, copy.Failure?.Message);
        Assert.Equal(CatalogMenuStatus.Draft, copy.Value!.Menu.Status);

        // Only the grouped food rides the copy, in the copied group; no
        // unsectioned placement is minted in the draft.
        var copiedItem = Assert.Single(copy.Value.Items);
        Assert.Equal(productId, copiedItem.ProductId);
        Assert.NotNull(copiedItem.SectionId);
        Assert.Contains(copy.Value.Sections, x => x.Id == copiedItem.SectionId);
        Assert.DoesNotContain(copy.Value.Items, x => x.SectionId is null);
        // The source menu still holds both foods.
        var source = (await service.GetMenuAsync(menuId)).Value!;
        Assert.Equal(2, source.Items.Count);
    }

    [Fact]
    public async Task Import_confirm_creates_the_food_in_its_group()
    {
        var service = Service();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            "section,name,price\nSides,Fries,100\n"));
        var staged = await service.StageImportAsync(stream, "menu.csv");
        Assert.True(staged.IsSuccess, staged.Failure?.Message);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value!.Session.Id, new ConfirmCatalogImportRequest());

        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);
        Assert.Equal(1, confirmed.Value!.Applied);
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var detail = (await service.GetMenuAsync(menu.Id)).Value!;
        var item = Assert.Single(detail.Items);
        Assert.Equal("Fries", item.ProductName);
        Assert.Equal("Sides",
            Assert.Single(detail.Sections, x => x.Id == item.SectionId).Name);
    }

    [Fact]
    public async Task Import_confirm_without_a_group_creates_nothing()
    {
        var service = Service();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            "name,price\nFries,100\n"));
        var staged = await service.StageImportAsync(stream, "menu.csv");
        Assert.True(staged.IsSuccess, staged.Failure?.Message);
        Assert.NotNull(Assert.Single(staged.Value!.Rows).Error);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());

        Assert.False(confirmed.IsSuccess);
        var listed = await service.ListProductsAsync(1, 50, "Fries");
        Assert.Equal(0, listed.Value!.TotalCount);
    }
}
