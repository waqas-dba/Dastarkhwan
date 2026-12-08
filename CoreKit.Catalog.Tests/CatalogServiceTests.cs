using System.Security.Claims;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Core Catalog coverage (D-076, CAT-02..CAT-06): products, the lazily initialized
/// default menu, menus, sections and placements — on the same provider-selectable
/// harness as the Store suite (D-062): SQLite in-memory by default, a per-test
/// PostgreSQL scratch database when ConnectionStrings__Default is configured.
/// On SQLite the advisory lock is skipped, so SQLite proves the unique indexes
/// and every sequential path; the PostgreSQL mode is what executes the lock.
/// COMPILE-VERIFIED ONLY in the authoring sandbox — the first executed verdict
/// is CI (the standing project caveat).
/// </summary>
public sealed class CatalogServiceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogServiceTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service(ICatalogPermissionChecker? checker, bool withActor = true)
    {
        var accessor = new HttpContextAccessor();
        if (withActor)
        {
            accessor.HttpContext = new DefaultHttpContext();
            accessor.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", _actor.ToString()) }, "test"));
        }
        return new CatalogService(_db, _tenant, accessor, _time, _stores, checker, _tenantStatus);
    }

    private static FakeCatalogPermissionChecker AllowAll => new(allowAll: true);

    /// <summary>Registers a tenant + its store and points the ambient tenant at it.</summary>
    private StoreSummary SetupTenant(Guid tenantId)
    {
        _tenant.Id = tenantId;
        return _stores.AddStore(tenantId);
    }

    private async Task<CatalogProductDto> CreateProductAsync(Guid tenantId, string name = "Chicken Burger",
        decimal? basePrice = 450m, string? nameUrdu = null)
    {
        SetupTenant(tenantId);
        var result = await Service(AllowAll).CreateProductAsync(
            new CreateCatalogProductRequest(name, nameUrdu, "A grilled chicken burger", null, null, basePrice));
        Assert.True(result.IsSuccess);
        return result.Value!;
    }

    // ------------------------------------------------------------------ products

    [Fact]
    public async Task Create_product_stores_bilingual_fields_and_defaults()
    {
        var tenantId = Guid.NewGuid();

        var product = await CreateProductAsync(tenantId, "Chicken Burger", 450m, "چکن برگر");

        Assert.Equal(tenantId, product.TenantId);
        Assert.Equal("Chicken Burger", product.Name);
        Assert.Equal("چکن برگر", product.NameUrdu);
        Assert.Equal(450m, product.BasePrice);
        Assert.Equal("PKR", product.Currency);
        Assert.True(product.IsActive);
        var audit = await _db.AuditLogs.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal("catalog.product_created", audit.Operation);
        Assert.Equal(_actor, audit.ActorId);
    }

    [Fact]
    public async Task Create_product_rejects_a_missing_name_and_out_of_range_prices()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);

        var noName = await service.CreateProductAsync(new CreateCatalogProductRequest("  "));
        Assert.False(noName.IsSuccess);
        Assert.Equal("catalog.validation", noName.Failure!.Code);

        var negative = await service.CreateProductAsync(new CreateCatalogProductRequest("Fries", BasePrice: -1m));
        Assert.False(negative.IsSuccess);
        Assert.Equal("catalog.validation", negative.Failure!.Code);

        // Beyond numeric(18,2): must be a validation failure, not a 22003-driven 500.
        var tooLarge = await service.CreateProductAsync(
            new CreateCatalogProductRequest("Fries", BasePrice: 10_000_000_000_000_000m));
        Assert.False(tooLarge.IsSuccess);
        Assert.Equal("catalog.validation", tooLarge.Failure!.Code);
        Assert.Equal(0, await _db.Products.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Create_product_rejects_an_unsupported_currency_and_a_non_url_image()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);

        var currency = await service.CreateProductAsync(new CreateCatalogProductRequest("Fries", Currency: "USD"));
        Assert.False(currency.IsSuccess);
        Assert.Equal("catalog.validation", currency.Failure!.Code);

        var image = await service.CreateProductAsync(new CreateCatalogProductRequest("Fries", ImageUrl: "not-a-url"));
        Assert.False(image.IsSuccess);
        Assert.Equal("catalog.validation", image.Failure!.Code);
    }

    [Fact]
    public async Task Update_product_audits_a_price_change_distinctly()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);

        var updated = await service.UpdateProductAsync(product.Id, new UpdateCatalogProductRequest(
            "Chicken Burger", null, "A grilled chicken burger", null, null, 475m, "PKR"));
        Assert.True(updated.IsSuccess);
        Assert.Equal(475m, updated.Value!.BasePrice);

        var renamed = await service.UpdateProductAsync(product.Id, new UpdateCatalogProductRequest(
            "Chicken Burger Deluxe", null, "A grilled chicken burger", null, null, 475m, "PKR"));
        Assert.True(renamed.IsSuccess);

        var operations = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).OrderBy(x => x.OccurredAtUtc).Select(x => x.Operation).ToListAsync();
        Assert.Contains("catalog.product_price_changed", operations);
        Assert.Contains("catalog.product_updated", operations);
    }

    [Fact]
    public async Task Deactivate_product_is_idempotent_and_blocks_nothing_else()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);

        var first = await service.DeactivateProductAsync(product.Id);
        Assert.True(first.IsSuccess);
        Assert.False(first.Value!.IsActive);
        var second = await service.DeactivateProductAsync(product.Id);
        Assert.True(second.IsSuccess);
        Assert.False(second.Value!.IsActive);
        var back = await service.ActivateProductAsync(product.Id);
        Assert.True(back.IsSuccess);
        Assert.True(back.Value!.IsActive);
    }

    [Fact]
    public async Task List_products_pages_and_searches_both_languages()
    {
        var tenantId = Guid.NewGuid();
        await CreateProductAsync(tenantId, "Chicken Burger", 450m, "چکن برگر");
        await CreateProductAsync(tenantId, "Beef Burger", 550m);
        await CreateProductAsync(tenantId, "Mint Margarita", 250m);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);

        var page = await service.ListProductsAsync(1, 2, null);
        Assert.Equal(3, page.TotalCount);
        Assert.Equal(2, page.Items.Count);

        var search = await service.ListProductsAsync(1, 20, "برگر");
        Assert.Equal(1, search.TotalCount);
        Assert.Equal("Chicken Burger", search.Items[0].Name);
    }

    // ------------------------------------------------------------- default menu

    [Fact]
    public async Task First_catalog_call_lazily_creates_exactly_one_default_menu()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);

        var first = await service.GetDefaultMenuAsync();
        Assert.True(first.IsSuccess);
        Assert.True(first.Value!.IsDefault);
        Assert.Equal("Menu", first.Value.Name);
        Assert.Equal(CatalogMenuStatus.Draft, first.Value.Status);
        Assert.False(first.Value.IsPublished);

        var second = await service.GetDefaultMenuAsync();
        Assert.Equal(first.Value.Id, second.Value!.Id);
        Assert.Equal(1, await _db.Menus.IgnoreQueryFilters().CountAsync(x => x.IsDefault));
        var audit = await _db.AuditLogs.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal("catalog.default_menu_created", audit.Operation);
    }

    [Fact]
    public async Task List_menus_also_ensures_the_default_menu()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);

        var page = await Service(AllowAll).ListMenusAsync(1, 20);

        Assert.Equal(1, page.TotalCount);
        Assert.True(page.Items[0].IsDefault);
    }

    // -------------------------------------------------------------------- menus

    [Fact]
    public async Task Create_menu_keeps_the_default_and_archives_by_transition()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);

        var created = await service.CreateMenuAsync(new CreateCatalogMenuRequest("Breakfast", "ناشتہ"));
        Assert.True(created.IsSuccess);
        Assert.False(created.Value!.IsDefault);

        var archived = await service.ArchiveMenuAsync(created.Value.Id);
        Assert.True(archived.IsSuccess);
        Assert.Equal(CatalogMenuStatus.Archived, archived.Value!.Status);

        var again = await service.ArchiveMenuAsync(created.Value.Id);
        Assert.False(again.IsSuccess);
        Assert.Equal("catalog.invalid_transition", again.Failure!.Code);
        Assert.Equal(409, again.Failure.HttpStatus);

        var edit = await service.UpdateMenuAsync(created.Value.Id,
            new UpdateCatalogMenuRequest("Breakfast", null, null, 0));
        Assert.False(edit.IsSuccess);
        Assert.Equal("catalog.menu_archived", edit.Failure!.Code);
    }

    [Fact]
    public async Task The_default_menu_cannot_be_archived()
    {
        // Decision 6's invariant: exactly one default DRAFT menu per store. If the
        // default could be archived, lazy init would count it as existing while
        // every content operation refuses it — a permanently deadlocked catalog.
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var menu = (await service.GetDefaultMenuAsync()).Value!;

        var result = await service.ArchiveMenuAsync(menu.Id);

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.invalid_transition", result.Failure!.Code);
        var current = await service.GetDefaultMenuAsync();
        Assert.Equal(CatalogMenuStatus.Draft, current.Value!.Status);
    }

    // ----------------------------------------------------------------- sections

    [Fact]
    public async Task Sections_are_unique_per_menu_and_deactivate_idempotently()
    {
        var tenantId = Guid.NewGuid();
        SetupTenant(tenantId);
        var service = Service(AllowAll);
        var menu = (await service.GetDefaultMenuAsync()).Value!;

        var section = await service.CreateSectionAsync(menu.Id, new CreateCatalogMenuSectionRequest("Burgers", "برگر"));
        Assert.True(section.IsSuccess);

        var duplicate = await service.CreateSectionAsync(menu.Id, new CreateCatalogMenuSectionRequest("Burgers"));
        Assert.False(duplicate.IsSuccess);
        Assert.Equal("catalog.section_name_taken", duplicate.Failure!.Code);
        Assert.Equal(409, duplicate.Failure.HttpStatus);

        var off = await service.DeactivateSectionAsync(menu.Id, section.Value!.Id);
        Assert.True(off.IsSuccess);
        Assert.False(off.Value!.IsActive);
        var offAgain = await service.DeactivateSectionAsync(menu.Id, section.Value.Id);
        Assert.True(offAgain.IsSuccess);
    }

    // -------------------------------------------------------------------- items

    [Fact]
    public async Task Add_item_resolves_price_from_item_then_product_base()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId, "Chicken Burger", 450m);
        var priceless = await CreateProductAsync(tenantId, "Seasonal Special", null);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);
        var menu = (await service.GetDefaultMenuAsync()).Value!;

        var withBase = await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id));
        Assert.True(withBase.IsSuccess);
        Assert.Equal(450m, withBase.Value!.ResolvedPrice);
        Assert.Null(withBase.Value.Price);

        var withOwn = await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(priceless.Id, Price: 999m));
        Assert.True(withOwn.IsSuccess);
        Assert.Equal(999m, withOwn.Value!.ResolvedPrice);

        var detail = await service.GetMenuAsync(menu.Id);
        Assert.True(detail.IsSuccess);
        Assert.Equal(2, detail.Value!.Items.Count);
    }

    [Fact]
    public async Task Add_item_rejects_duplicates_in_one_section_but_allows_another_section()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var burgers = (await service.CreateSectionAsync(menu.Id, new CreateCatalogMenuSectionRequest("Burgers"))).Value!;
        var deals = (await service.CreateSectionAsync(menu.Id, new CreateCatalogMenuSectionRequest("Deals"))).Value!;

        var first = await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id, burgers.Id));
        Assert.True(first.IsSuccess);
        var duplicate = await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id, burgers.Id));
        Assert.False(duplicate.IsSuccess);
        Assert.Equal("catalog.duplicate_item", duplicate.Failure!.Code);
        var otherSection = await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id, deals.Id));
        Assert.True(otherSection.IsSuccess);
    }

    [Fact]
    public async Task Add_item_with_a_foreign_section_or_product_answers_not_found()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var otherMenu = (await service.CreateMenuAsync(new CreateCatalogMenuRequest("Other"))).Value!;
        var foreignSection = (await service.CreateSectionAsync(otherMenu.Id, new CreateCatalogMenuSectionRequest("Elsewhere"))).Value!;

        var badSection = await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id, foreignSection.Id));
        Assert.False(badSection.IsSuccess);
        Assert.Equal("catalog.not_found", badSection.Failure!.Code);

        var badProduct = await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(Guid.NewGuid()));
        Assert.False(badProduct.IsSuccess);
        Assert.Equal("catalog.not_found", badProduct.Failure!.Code);
    }

    [Fact]
    public async Task Remove_item_deletes_the_draft_placement_and_bumps_the_draft_revision()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var item = (await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id))).Value!;

        // AsNoTracking + a captured VALUE: the service mutates the tracked menu
        // instance on this same context, so comparing two tracked loads would
        // compare the instance against itself.
        var versionBefore = (await _db.Menus.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == menu.Id)).Version;
        var removed = await service.RemoveMenuItemAsync(menu.Id, item.Id);
        Assert.True(removed.IsSuccess);
        Assert.Equal(0, await _db.MenuItems.CountAsync(x => x.MenuId == menu.Id));
        var versionAfter = (await _db.Menus.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == menu.Id)).Version;
        Assert.Equal(versionBefore + 1, versionAfter);
        // The product itself survives placement removal untouched.
        Assert.Equal(1, await _db.Products.IgnoreQueryFilters().CountAsync(x => x.Id == product.Id));
    }

    [Fact]
    public async Task Update_item_audits_a_price_change_distinctly()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var item = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(product.Id, Price: 400m))).Value!;

        var updated = await service.UpdateMenuItemAsync(menu.Id, item.Id, new UpdateCatalogMenuItemRequest(
            null, 425m, null, null, 0, true, true, true, true, true));
        Assert.True(updated.IsSuccess);
        Assert.Equal(425m, updated.Value!.Price);

        var operations = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).Select(x => x.Operation).ToListAsync();
        Assert.Contains("catalog.menu_item_price_changed", operations);
    }
}
