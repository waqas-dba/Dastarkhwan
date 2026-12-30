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
/// Round 6 of the B-fix program (D-128): B-22 import rows carrying images,
/// modifier specs and prep notes; B-23 product/menu copy; B-24 product prep
/// notes; B-25(a) permanent delete (order-history guard reversed by the
/// owner 2026-12-16 — see CatalogProductDeleteTests); B-25(b) the menus
/// list search. Same harness as the rest of the suite.
/// </summary>
public sealed class CatalogBfixRound6Tests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogBfixRound6Tests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private static FakeCatalogPermissionChecker AllowAll => new(allowAll: true);

    private CatalogService Service()
        => new(_db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
            AllowAll, _tenantStatus, branches: _stores, entitlements: new FakeEntitlementReader());

    private void SetupTenant()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
    }

    private async Task<CatalogProductDto> CreateProductAsync(CatalogService service, string name,
        decimal? price = 500m, string? prepNotes = null)
    {
        var result = await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest(name, BasePrice: price, PrepNotes: prepNotes));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        return result.Value!;
    }

    // ------------------------------------------------------------------ B-24

    [Fact]
    public async Task B24_prep_notes_round_trip_on_the_product_and_freeze_into_the_published_snapshot()
    {
        SetupTenant();
        var service = Service();
        var product = await CreateProductAsync(service, "Karahi", prepNotes: "Desi ghee only");
        Assert.Equal("Desi ghee only", product.PrepNotes);

        var updated = await service.UpdateProductAsync(product.Id, new UpdateCatalogProductRequest("Karahi", null, null, 500m, "PKR", "Desi ghee only; extra green chillies"));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        Assert.Equal("Desi ghee only; extra green chillies", updated.Value!.PrepNotes);

        var menu = await service.GetDefaultMenuAsync();
        var placed = await CatalogSeed.AddItemAsync(service, menu.Value!.Id,
            new CreateCatalogMenuItemRequest(product.Id));
        Assert.True(placed.IsSuccess, placed.Failure?.Message);
        var published = await service.PublishMenuAsync(menu.Value.Id);
        Assert.True(published.IsSuccess, published.Failure?.Message);

        // The snapshot froze the notes for the trusted read / kitchen path…
        var snapshot = await _db.PublishedMenus.IgnoreQueryFilters().SingleAsync();
        var content = CatalogPublishedContentSerializer.Deserialize(snapshot.Content);
        Assert.NotNull(content);
        var item = Assert.Single(content!.Sections.SelectMany(x => x.Items)
            .Concat(content.UnsectionedItems));
        Assert.Equal("Desi ghee only; extra green chillies", item.PrepNotes);

        // …while the PUBLIC menu item type has no prep-notes member at all.
        Assert.Null(typeof(CatalogPublicMenuItemDto).GetProperty("PrepNotes"));
    }

    [Fact]
    public async Task B24_prep_notes_over_the_cap_are_rejected()
    {
        SetupTenant();
        var service = Service();
        var result = await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Karahi", PrepNotes: new string('x', 1001)));
        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.validation", result.Failure!.Code);
    }

    // ------------------------------------------------------------------ B-22

    [Fact]
    public async Task B22_a_modifier_carrying_row_stages_reviews_and_confirms_onto_the_product()
    {
        SetupTenant();
        var service = Service();
        var groups = new[]
        {
            new CatalogImportModifierGroupSpecDto("Extras", IsRequired: true, MinSelections: 1, MaxSelections: 2, DisplayOrder: 0, new[]
                {
                    new CatalogImportModifierSpecDto("Extra Cheese", PriceDelta: 80m),
                    new CatalogImportModifierSpecDto("Extra Sauce", PriceDelta: 0m, DisplayOrder: 1)
                })
        };
        var staged = await service.StageImportRowsAsync(new StageCatalogImportRowsRequest("menu.xlsx",
            new[]
            {
                new StageCatalogImportRowDto(null, "Mains", "Zinger", null, 550m, false, null, ImageUrl: "https://example.com/zinger.png", ModifierGroups: groups, PrepNotes: "Fry fresh, never hold"),
                // A row WITHOUT the new fields behaves exactly as before.
                new StageCatalogImportRowDto(null, "Mains", "Plain Fries", null, 200m, false, null)
            }));
        Assert.True(staged.IsSuccess, staged.Failure?.Message);
        var rows = staged.Value!.Rows.OrderBy(x => x.ProductName).ToArray();
        var plain = rows.Single(x => x.ProductName == "Plain Fries");
        Assert.Null(plain.ImageUrl);
        Assert.Null(plain.PrepNotes);
        Assert.Empty(plain.ModifierGroups!);
        var zinger = rows.Single(x => x.ProductName == "Zinger");
        Assert.Null(zinger.Error);
        Assert.Equal("https://example.com/zinger.png", zinger.ImageUrl);
        Assert.Equal("Fry fresh, never hold", zinger.PrepNotes);
        var stagedGroup = Assert.Single(zinger.ModifierGroups!);
        Assert.Equal("Extras", stagedGroup.Name);
        Assert.Equal(2, stagedGroup.Modifiers.Count);

        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);
        Assert.Equal(2, confirmed.Value!.Applied);

        var products = (await service.ListProductsAsync(1, 20, "Zinger")).Value!;
        var product = Assert.Single(products.Items);
        Assert.Equal("https://example.com/zinger.png", product.ImageUrl);
        Assert.Equal("Fry fresh, never hold", product.PrepNotes);

        var detail = await service.GetProductDetailAsync(product.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Message);
        var group = Assert.Single(detail.Value!.ModifierGroups);
        Assert.Equal("Extras", group.Name);
        Assert.True(group.IsRequired);
        Assert.Equal(1, group.MinSelections);
        Assert.Equal(2, group.MaxSelections);
        Assert.Equal(new[] { "Extra Cheese", "Extra Sauce" },
            group.Modifiers.OrderBy(m => m.DisplayOrder).Select(m => m.Name).ToArray());
        Assert.Contains(group.Modifiers, m => m.Name == "Extra Cheese" && m.PriceDelta == 80m);
    }

    [Fact]
    public async Task Import_row_with_another_tenants_media_reference_is_a_staging_row_error()
    {
        SetupTenant();
        var service = Service();
        var foreign = $"/media/files/{Guid.NewGuid():N}/{Guid.NewGuid():N}.png";
        var own = $"/media/files/{_tenant.Id!.Value:N}/{Guid.NewGuid():N}.png";
        var staged = await service.StageImportRowsAsync(new StageCatalogImportRowsRequest(null,
            new[]
            {
                new StageCatalogImportRowDto(null, "Mains", "Foreign Photo", null, 100m, false, null, ImageUrl: foreign),
                new StageCatalogImportRowDto(null, "Mains", "Own Photo", null, 100m, false, null, ImageUrl: own)
            }));
        Assert.True(staged.IsSuccess, staged.Failure?.Message);
        var foreignRow = staged.Value!.Rows.Single(x => x.ProductName == "Foreign Photo");
        Assert.NotNull(foreignRow.Error);
        Assert.Contains("this tenant's uploaded media", foreignRow.Error);
        var ownRow = staged.Value.Rows.Single(x => x.ProductName == "Own Photo");
        Assert.Null(ownRow.Error);
    }

    [Fact]
    public async Task B22_an_invalid_modifier_spec_is_a_staging_row_error_not_a_confirm_loss()
    {
        SetupTenant();
        var service = Service();
        // A required group must force at least one selection (the product
        // CRUD rule): min 0 on a required group is invalid at staging.
        var groups = new[]
        {
            new CatalogImportModifierGroupSpecDto("Bad", IsRequired: true, MinSelections: 0, MaxSelections: 1, DisplayOrder: 0, new[] { new CatalogImportModifierSpecDto("Only") })
        };
        var staged = await service.StageImportRowsAsync(new StageCatalogImportRowsRequest(null,
            new[]
            {
                new StageCatalogImportRowDto(null, null, "Broken", null, 100m, false, null, ModifierGroups: groups)
            }));
        Assert.True(staged.IsSuccess, staged.Failure?.Message);
        var row = Assert.Single(staged.Value!.Rows);
        Assert.NotNull(row.Error);

        // …and the errored row blocks the confirm like any other row error.
        var confirmed = await service.ConfirmImportAsync(
            staged.Value.Session.Id, new ConfirmCatalogImportRequest());
        Assert.False(confirmed.IsSuccess);
        Assert.Equal("catalog.import_rows_invalid", confirmed.Failure!.Code);
    }

    // ------------------------------------------------------------------ B-23

    [Fact]
    public async Task B23_product_copy_is_deep_inactive_and_shares_addon_groups()
    {
        SetupTenant();
        var service = Service();
        var source = await CreateProductAsync(service, "Burger", prepNotes: "Toast the bun");
        var variant = await service.CreateVariantAsync(source.Id,
            new CreateCatalogVariantRequest("Large", Price: 800m));
        Assert.True(variant.IsSuccess, variant.Failure?.Message);
        var group = await service.CreateModifierGroupAsync(source.Id,
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 2));
        Assert.True(group.IsSuccess, group.Failure?.Message);
        var modifier = await service.CreateModifierAsync(source.Id, group.Value!.Id,
            new CreateCatalogModifierRequest("Extra Cheese", PriceDelta: 80m));
        Assert.True(modifier.IsSuccess, modifier.Failure?.Message);
        var menu = await service.GetDefaultMenuAsync();
        var placed = await CatalogSeed.AddItemAsync(service, menu.Value!.Id,
            new CreateCatalogMenuItemRequest(source.Id, Price: 550m));
        Assert.True(placed.IsSuccess, placed.Failure?.Message);

        var copy = await service.CopyProductAsync(source.Id);
        Assert.True(copy.IsSuccess, copy.Failure?.Message);
        var detail = copy.Value!;
        Assert.NotEqual(source.Id, detail.Product.Id);
        Assert.Equal("Burger (Copy)", detail.Product.Name);
        // The copy starts INACTIVE even though the source is live.
        Assert.False(detail.Product.IsActive);
        Assert.True(source.IsActive);
        Assert.Equal("Toast the bun", detail.Product.PrepNotes);
        var copiedVariant = Assert.Single(detail.Variants);
        Assert.Equal("Large", copiedVariant.Name);
        Assert.Equal(800m, copiedVariant.Price);
        Assert.NotEqual(variant.Value!.Id, copiedVariant.Id);
        // Reusable groups (2026-12-16, plan-stated semantic change):
        // the copy SHARES the source's add-on group — same group id,
        // both foods listed as assigned — instead of a deep copy.
        var copiedGroup = Assert.Single(detail.ModifierGroups);
        Assert.Equal(group.Value!.Id, copiedGroup.Id);
        Assert.Equal("Extras", copiedGroup.Name);
        Assert.Equal(2, copiedGroup.AssignedProducts!.Count);
        var copiedModifier = Assert.Single(copiedGroup.Modifiers);
        Assert.Equal(modifier.Value!.Id, copiedModifier.Id);
        Assert.Equal("Extra Cheese", copiedModifier.Name);
        Assert.Equal(80m, copiedModifier.PriceDelta);

        // The placement was copied for the new product on the same menu.
        var menuDetail = await service.GetMenuAsync(menu.Value.Id);
        Assert.Contains(menuDetail.Value!.Items, i => i.ProductId == detail.Product.Id && i.Price == 550m);

        // Product independence: editing the copy leaves the source untouched
        // (the shared group above is the deliberate exception).
        var edited = await service.UpdateProductAsync(detail.Product.Id, new UpdateCatalogProductRequest("Burger Copy Renamed", null, null, 999m, "PKR", null));
        Assert.True(edited.IsSuccess, edited.Failure?.Message);
        var sourceAfter = await service.GetProductAsync(source.Id);
        Assert.Equal("Burger", sourceAfter.Value!.Name);
        Assert.Equal(500m, sourceAfter.Value.BasePrice);
    }

    [Fact]
    public async Task B23_menu_copy_is_an_unpublished_draft_with_sections_items_and_branches()
    {
        SetupTenant();
        var service = Service();
        var product = await CreateProductAsync(service, "Fries");
        var menu = await service.CreateMenuAsync(new CreateCatalogMenuRequest("Dinner"));
        Assert.True(menu.IsSuccess, menu.Failure?.Message);
        var section = await service.CreateSectionAsync(menu.Value!.Id,
            new CreateCatalogMenuSectionRequest("Sides"));
        Assert.True(section.IsSuccess, section.Failure?.Message);
        var item = await CatalogSeed.AddItemAsync(service, menu.Value.Id,
            new CreateCatalogMenuItemRequest(product.Id, section.Value.Id, Price: 250m));
        Assert.True(item.IsSuccess, item.Failure?.Message);
        var published = await service.PublishMenuAsync(menu.Value.Id);
        Assert.True(published.IsSuccess, published.Failure?.Message);
        Assert.True(published.Value!.IsPublished);

        var copy = await service.CopyMenuAsync(menu.Value.Id);
        Assert.True(copy.IsSuccess, copy.Failure?.Message);
        var detail = copy.Value!;
        Assert.NotEqual(menu.Value.Id, detail.Menu.Id);
        Assert.Equal("Dinner (Copy)", detail.Menu.Name);
        Assert.Equal(CatalogMenuStatus.Draft, detail.Menu.Status);
        // Unpublished even though the source is live.
        Assert.False(detail.Menu.IsPublished);
        Assert.False(detail.Menu.IsDefault);
        var copiedSection = Assert.Single(detail.Sections);
        Assert.Equal("Sides", copiedSection.Name);
        Assert.NotEqual(section.Value!.Id, copiedSection.Id);
        var copiedItem = Assert.Single(detail.Items);
        Assert.Equal(product.Id, copiedItem.ProductId);
        Assert.Equal(copiedSection.Id, copiedItem.SectionId);
        Assert.Equal(250m, copiedItem.Price);
        Assert.NotEqual(item.Value!.Id, copiedItem.Id);
    }

    // ------------------------------------------------------------------ B-25(a)

    [Fact]
    public async Task B25a_a_never_placed_product_hard_deletes()
    {
        SetupTenant();
        var service = Service();
        var product = await CreateProductAsync(service, "Seasonal Special");

        var deleted = await service.DeleteProductAsync(product.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);
        var after = await service.GetProductAsync(product.Id);
        Assert.False(after.IsSuccess);
        Assert.Equal("catalog.not_found", after.Failure!.Code);
    }

    [Fact]
    public async Task B25a_a_placed_product_permanently_deletes_with_its_placement()
    {
        SetupTenant();
        var service = Service();
        var product = await CreateProductAsync(service, "Placed Once");
        var menu = await service.GetDefaultMenuAsync();
        var placed = await CatalogSeed.AddItemAsync(service, menu.Value!.Id,
            new CreateCatalogMenuItemRequest(product.Id));
        Assert.True(placed.IsSuccess, placed.Failure?.Message);

        var deleted = await service.DeleteProductAsync(product.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);
        var menuAfter = await service.GetMenuAsync(menu.Value.Id);
        Assert.DoesNotContain(menuAfter.Value!.Items, i => i.ProductId == product.Id);
    }

    [Fact]
    public async Task B25a_a_product_with_order_history_still_deletes_and_repeat_delete_is_404()
    {
        // Owner reversal 2026-12-16: order history no longer blocks
        // deletion — order lines snapshot name/variant/modifiers/prices
        // as sold and hold no FK to Catalog (the cross-module proof
        // with real order rows is in Dastarkhwan.Integration.Tests;
        // live-menu immediacy is CatalogProductDeleteTests). The
        // former catalog.product_has_orders refusal is gone.
        SetupTenant();
        var service = Service();
        var product = await CreateProductAsync(service, "Best Seller");
        var menu = await service.GetDefaultMenuAsync();
        var placed = await CatalogSeed.AddItemAsync(service, menu.Value!.Id,
            new CreateCatalogMenuItemRequest(product.Id));
        Assert.True(placed.IsSuccess, placed.Failure?.Message);

        var deleted = await service.DeleteProductAsync(product.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);
        var after = await service.GetProductAsync(product.Id);
        Assert.False(after.IsSuccess);
        Assert.Equal("catalog.not_found", after.Failure!.Code);

        var again = await service.DeleteProductAsync(product.Id);
        Assert.False(again.IsSuccess);
        Assert.Equal("catalog.not_found", again.Failure!.Code);
        Assert.Equal(404, again.Failure.HttpStatus);
    }

    // ------------------------------------------------------------------ B-25(b)

    [Fact]
    public async Task B25b_the_menus_list_searches_by_name()
    {
        SetupTenant();
        var service = Service();
        await service.CreateMenuAsync(new CreateCatalogMenuRequest("Breakfast Menu"));
        await service.CreateMenuAsync(new CreateCatalogMenuRequest("Dinner Menu"));

        var all = (await service.ListMenusAsync(1, 20)).Value!;
        Assert.Equal(3, all.TotalCount); // + the lazily created default menu

        // The products pattern is a plain contains (case-sensitive LIKE on
        // Postgres, instr on SQLite) — the search term matches case as typed.
        var found = (await service.ListMenusAsync(1, 20, "Break")).Value!;
        Assert.Equal(1, found.TotalCount);
        Assert.Equal("Breakfast Menu", Assert.Single(found.Items).Name);

        var none = (await service.ListMenusAsync(1, 20, "no-such-menu")).Value!;
        Assert.Equal(0, none.TotalCount);
    }
}
