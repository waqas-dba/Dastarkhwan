using System.Text;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Catalog.Tests.Support;
using CoreKit.Catalog.Validation;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Catalog P4–P7 backend fixes (2026-12-12, audit BE/QA/SEC findings):
/// append-order + atomic reorder + no-op writes (P4), publish honesty —
/// serving warning, sellable definition, structured problems, branch
/// override warnings, no-change publish, snapshot health, display price
/// (P5), import outcome detail / concurrency / formula reversal / enum
/// guard (P6), stamps, resolver predicates, case-insensitive search and
/// uniqueness, audit values (P7). Held items (multi-menu serving model,
/// sold-out overlay, media/proof posture, export widening, Urdu, currency)
/// are deliberately NOT exercised as changed behaviour.
/// </summary>
public sealed class CatalogP4P7Tests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();
    private Guid _tenantId;
    private Guid _storeId;

    public CatalogP4P7Tests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service() => new(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
        _stores, new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus,
        branches: _stores, entitlements: new FakeEntitlementReader());

    private CatalogResolver Resolver() => new(_db, _lookup, _entitlements, _stores);

    private async Task<(CatalogMenuDto Menu, CatalogProductDto Product)> SetupAsync(decimal? basePrice = 450m)
    {
        _tenantId = Guid.NewGuid();
        _tenant.Id = _tenantId;
        var store = _stores.AddStore(_tenantId);
        _storeId = store.StoreId;
        _lookup.AddStore(_tenantId, store.StoreId, "al-noor", "Al Noor");
        _entitlements.GrantBoolean(_tenantId, StoreFeatureKeys.DigitalMenu);
        var service = Service();
        var product = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: basePrice))).Value!;
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        return (menu, product);
    }

    private async Task<int> AuditCountAsync(string? operation = null)
        => await _db.AuditLogs.IgnoreQueryFilters()
            .CountAsync(x => operation == null || x.Operation == operation);

    // ---- P4: append order -------------------------------------------------

    [Fact]
    public async Task New_sections_and_items_append_after_existing_max()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        var first = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Burgers"))).Value!;
        var second = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Drinks"))).Value!;
        Assert.Equal(0, first.DisplayOrder);
        Assert.Equal(1, second.DisplayOrder);

        var other = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Fries", BasePrice: 200m))).Value!;
        var item1 = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(product.Id, first.Id))).Value!;
        var item2 = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(other.Id, first.Id))).Value!;
        Assert.Equal(0, item1.DisplayOrder);
        Assert.Equal(1, item2.DisplayOrder);
        // An explicit non-zero order is still honoured.
        var explicitSection = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Sweets", DisplayOrder: 50))).Value!;
        Assert.Equal(50, explicitSection.DisplayOrder);
    }

    [Fact]
    public async Task Import_confirm_preserves_sheet_order_for_sections_and_items()
    {
        await SetupAsync();
        var service = Service();
        var staged = (await service.StageImportRowsAsync(new StageCatalogImportRowsRequest("sheet",
            new[]
            {
                new StageCatalogImportRowDto(null, "Burgers", "Burger One", null, null, 100m, false, null),
                new StageCatalogImportRowDto(null, "Drinks", "Cola", null, null, 50m, false, null),
                new StageCatalogImportRowDto(null, "Burgers", "Burger Two", null, null, 120m, false, null),
            }))).Value!;
        var confirmed = await service.ConfirmImportAsync(staged.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);

        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var detail = (await service.GetMenuAsync(menu.Id)).Value!;
        Assert.Equal(new[] { "Burgers", "Drinks" },
            detail.Sections.OrderBy(s => s.DisplayOrder).Select(s => s.Name).ToArray());
        var burgers = detail.Sections.Single(s => s.Name == "Burgers");
        Assert.Equal(new[] { "Burger One", "Burger Two" },
            detail.Items.Where(i => i.SectionId == burgers.Id)
                .OrderBy(i => i.DisplayOrder).Select(i => i.ProductName).ToArray());
    }

    // ---- P4: no-op writes ---------------------------------------------------

    [Fact]
    public async Task Identical_product_menu_and_item_updates_do_not_bump_or_audit()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        var item = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(product.Id))).Value!;
        await service.PublishMenuAsync(menu.Id);
        var auditsBefore = await AuditCountAsync();

        Assert.True((await service.UpdateProductAsync(product.Id, new UpdateCatalogProductRequest(
            "Chicken Burger", null, null, null, null, 450m, "PKR"))).IsSuccess);
        var menuNow = (await service.GetMenuAsync(menu.Id)).Value!.Menu;
        Assert.True((await service.UpdateMenuAsync(menu.Id, new UpdateCatalogMenuRequest(
            menuNow.Name, menuNow.NameUrdu, menuNow.Description, menuNow.DisplayOrder))).IsSuccess);
        Assert.True((await service.UpdateMenuItemAsync(menu.Id, item.Id, new UpdateCatalogMenuItemRequest(
            null, null, null, null, item.DisplayOrder, true, true, true, true, true))).IsSuccess);

        Assert.Equal(auditsBefore, await AuditCountAsync());
        var detail = (await service.GetMenuAsync(menu.Id)).Value!;
        Assert.False(detail.Menu.HasUnpublishedChanges);
    }

    // ---- P4: reorder --------------------------------------------------------

    [Fact]
    public async Task Reorder_applies_atomically_with_one_bump_and_audit()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        var burgers = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Burgers"))).Value!;
        var drinks = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Drinks"))).Value!;
        var fries = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Fries", BasePrice: 200m))).Value!;
        var cola = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Cola", BasePrice: 100m))).Value!;
        var item1 = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(product.Id, burgers.Id))).Value!;
        var item2 = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(fries.Id, burgers.Id))).Value!;
        var item3 = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(cola.Id, drinks.Id))).Value!;
        await service.PublishMenuAsync(menu.Id);
        var auditsBefore = await AuditCountAsync();

        // Swap sections, swap the burger items, move Cola into Burgers.
        var reordered = await service.ReorderMenuAsync(menu.Id, new ReorderCatalogMenuRequest(
            new[] { drinks.Id, burgers.Id },
            new[]
            {
                new ReorderCatalogMenuSectionItems(drinks.Id, Array.Empty<Guid>()),
                new ReorderCatalogMenuSectionItems(burgers.Id, new[] { item2.Id, item1.Id, item3.Id }),
            }));
        Assert.True(reordered.IsSuccess, reordered.Failure?.Message);
        Assert.Equal(new[] { "Drinks", "Burgers" },
            reordered.Value!.Sections.OrderBy(s => s.DisplayOrder).Select(s => s.Name).ToArray());
        Assert.Equal(new[] { "Fries", "Chicken Burger", "Cola" },
            reordered.Value.Items.Where(i => i.SectionId == burgers.Id)
                .OrderBy(i => i.DisplayOrder).Select(i => i.ProductName).ToArray());
        Assert.True(reordered.Value.Menu.HasUnpublishedChanges);
        Assert.Equal(auditsBefore + 1, await AuditCountAsync());
        Assert.Equal(1, await AuditCountAsync("catalog.menu_reordered"));

        // The identical reorder again is a no-op: no bump, no audit.
        var again = await service.ReorderMenuAsync(menu.Id, new ReorderCatalogMenuRequest(
            new[] { drinks.Id, burgers.Id },
            new[]
            {
                new ReorderCatalogMenuSectionItems(drinks.Id, Array.Empty<Guid>()),
                new ReorderCatalogMenuSectionItems(burgers.Id, new[] { item2.Id, item1.Id, item3.Id }),
            }));
        Assert.True(again.IsSuccess);
        Assert.Equal(auditsBefore + 1, await AuditCountAsync());
    }

    [Fact]
    public async Task Reorder_rejects_non_permutation_duplicates_and_stale_stamp()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        var section = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Burgers"))).Value!;
        var item = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(product.Id, section.Id))).Value!;

        var missingItem = await service.ReorderMenuAsync(menu.Id, new ReorderCatalogMenuRequest(
            new[] { section.Id },
            new[] { new ReorderCatalogMenuSectionItems(section.Id, Array.Empty<Guid>()) }));
        Assert.False(missingItem.IsSuccess);
        Assert.Equal("catalog.validation", missingItem.Failure!.Code);

        var duplicate = await service.ReorderMenuAsync(menu.Id, new ReorderCatalogMenuRequest(
            new[] { section.Id, section.Id },
            new[] { new ReorderCatalogMenuSectionItems(section.Id, new[] { item.Id }) }));
        Assert.False(duplicate.IsSuccess);

        var foreign = await service.ReorderMenuAsync(menu.Id, new ReorderCatalogMenuRequest(
            new[] { Guid.NewGuid() },
            new[] { new ReorderCatalogMenuSectionItems(section.Id, new[] { item.Id }) }));
        Assert.False(foreign.IsSuccess);

        var stale = await service.ReorderMenuAsync(menu.Id, new ReorderCatalogMenuRequest(
            new[] { section.Id },
            new[] { new ReorderCatalogMenuSectionItems(section.Id, new[] { item.Id }) },
            ConcurrencyStamp: Guid.NewGuid()));
        Assert.False(stale.IsSuccess);
        Assert.Equal(409, stale.Failure!.HttpStatus);

        // Nothing moved.
        var detail = (await service.GetMenuAsync(menu.Id)).Value!;
        Assert.Equal(section.Id, Assert.Single(detail.Items).SectionId);
    }

    // ---- P5: publish honesty ------------------------------------------------

    [Fact]
    public async Task Publish_of_shadowed_menu_carries_serving_warning()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id));
        var first = await service.PublishMenuAsync(menu.Id);
        Assert.True(first.IsSuccess);
        Assert.Null(first.Value!.ServingWarning);

        var second = (await service.CreateMenuAsync(new CreateCatalogMenuRequest("Seasonal"))).Value!;
        await service.AddMenuItemAsync(second.Id, new CreateCatalogMenuItemRequest(product.Id));
        var shadowed = await service.PublishMenuAsync(second.Id);
        Assert.True(shadowed.IsSuccess);
        Assert.NotNull(shadowed.Value!.ServingWarning);
        Assert.Contains("Menu", shadowed.Value.ServingWarning);

        // M-4: the warning is not publish-response-only — the menu-detail
        // read and the menu list carry it for the shadowed published menu,
        // and stay null for the menu customers actually see.
        var detail = (await service.GetMenuAsync(second.Id)).Value!;
        Assert.NotNull(detail.Menu.ServingWarning);
        Assert.Contains("Menu", detail.Menu.ServingWarning);
        var primaryDetail = (await service.GetMenuAsync(menu.Id)).Value!;
        Assert.Null(primaryDetail.Menu.ServingWarning);
        var list = await service.ListMenusAsync(1, 20);
        Assert.NotNull(list.Items.Single(m => m.Id == second.Id).ServingWarning);
        Assert.Null(list.Items.Single(m => m.Id == menu.Id).ServingWarning);

        // An unpublished menu has nothing serving to warn about.
        var draft = (await service.CreateMenuAsync(new CreateCatalogMenuRequest("Draft only"))).Value!;
        Assert.Null((await service.GetMenuAsync(draft.Id)).Value!.Menu.ServingWarning);
        var listAfter = await service.ListMenusAsync(1, 20);
        Assert.Null(listAfter.Items.Single(m => m.Id == draft.Id).ServingWarning);
    }

    [Fact]
    public async Task Unavailable_priceless_and_unsatisfiable_items_do_not_block_publish()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id));
        var mystery = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Mystery Dish", BasePrice: null))).Value!;
        var group = (await service.CreateModifierGroupAsync(mystery.Id,
            new CreateCatalogModifierGroupRequest("Pick two", null, true, 2, 2))).Value!;
        await service.CreateModifierAsync(mystery.Id, group.Id,
            new CreateCatalogModifierRequest("Only choice", PriceDelta: 0m));
        // Sold out: its missing price and unsatisfiable group must not block.
        await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(mystery.Id, IsAvailable: false));

        var published = await service.PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess, published.Failure?.Message);
    }

    [Fact]
    public async Task Sellable_excludes_all_channels_off_and_branch_unavailable_everywhere()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        var branch = _stores.AddBranch(_tenantId, _storeId);
        var item = (await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(
            product.Id, DineIn: false, Takeaway: false, WhatsAppOrdering: false, Delivery: false))).Value!;
        var noChannel = await service.PublishMenuAsync(menu.Id);
        Assert.False(noChannel.IsSuccess);
        Assert.Contains(noChannel.Failure!.Problems!,
            p => p.Code == "catalog.publish_no_sellable_items");

        // Channels back on, but unavailable at the only branch: still not sellable.
        await service.UpdateMenuItemAsync(menu.Id, item.Id, new UpdateCatalogMenuItemRequest(
            null, null, null, null, item.DisplayOrder, true, true, true, true, true));
        await service.SetBranchOverrideAsync(menu.Id, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(null, IsAvailable: false));
        var branchOff = await service.PublishMenuAsync(menu.Id);
        Assert.False(branchOff.IsSuccess);
        Assert.Contains(branchOff.Failure!.Problems!,
            p => p.Code == "catalog.publish_no_sellable_items");
    }

    [Fact]
    public async Task Publish_problems_are_structured_with_product_names()
    {
        var (menu, _) = await SetupAsync(basePrice: null);
        var service = Service();
        var product = (await service.ListProductsAsync(1, 20, null)).Items[0];
        await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id));
        var result = await service.PublishMenuAsync(menu.Id);
        Assert.False(result.IsSuccess);
        Assert.Equal(422, result.Failure!.HttpStatus);
        var problem = Assert.Single(result.Failure.Problems!,
            p => p.Code == "catalog.publish_item_no_price");
        Assert.Equal("Chicken Burger", problem.ProductName);
        Assert.Contains("Chicken Burger", result.Failure.Message);
    }

    [Fact]
    public async Task Zero_and_dead_branch_override_prices_warn_on_publish()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        var branch = _stores.AddBranch(_tenantId, _storeId, name: "Main Branch");
        var item = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(product.Id))).Value!;
        await service.SetBranchOverrideAsync(menu.Id, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(0m));
        var zero = await service.PublishMenuAsync(menu.Id);
        Assert.True(zero.IsSuccess);
        Assert.Contains(zero.Value!.Warnings!,
            w => w.Contains("Main Branch") && w.Contains("priced at 0"));

        // A branch price that predates sizes becomes dead once a variant exists.
        await service.SetBranchOverrideAsync(menu.Id, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(500m));
        await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Large", Price: 650m));
        var dead = await service.PublishMenuAsync(menu.Id);
        Assert.True(dead.IsSuccess);
        Assert.Contains(dead.Value!.Warnings!, w => w.Contains("no longer applies"));
    }

    [Fact]
    public async Task No_change_publish_returns_current_without_new_snapshot()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id));
        var first = await service.PublishMenuAsync(menu.Id);
        Assert.Equal(1, first.Value!.PublishedVersion);

        var again = await service.PublishMenuAsync(menu.Id);
        Assert.True(again.IsSuccess);
        Assert.Equal(1, again.Value!.PublishedVersion);
        Assert.Equal(1, await _db.PublishedMenus.IgnoreQueryFilters().CountAsync());
        Assert.Equal(1, await AuditCountAsync("catalog.menu_published"));

        await service.UpdateProductAsync(product.Id, new UpdateCatalogProductRequest(
            "Chicken Burger", null, null, null, null, 475m, "PKR"));
        var changed = await service.PublishMenuAsync(menu.Id);
        Assert.Equal(2, changed.Value!.PublishedVersion);
    }

    [Fact]
    public async Task Corrupt_snapshot_reads_as_not_published_and_needing_republish()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id));
        await service.PublishMenuAsync(menu.Id);

        var snapshot = await _db.PublishedMenus.IgnoreQueryFilters().SingleAsync();
        snapshot.Content = "{\"sourceDraftVersion\":1,\"sections\":[null],\"unsectionedItems\":[],\"branchIds\":[]}";
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var detail = (await service.GetMenuAsync(menu.Id)).Value!;
        Assert.False(detail.Menu.IsPublished);
        Assert.True(detail.Menu.HasUnpublishedChanges);
        Assert.Null(await Resolver().GetPublicMenuAsync("al-noor"));
        // Nested-null documents never deserialize into a usable snapshot.
        Assert.Null(CatalogPublishedContentSerializer.Deserialize(snapshot.Content));
        Assert.Null(CatalogPublishedContentSerializer.Deserialize(
            "{\"sourceDraftVersion\":0,\"sections\":[],\"unsectionedItems\":[{\"menuItemId\":\"" +
            Guid.NewGuid() + "\",\"variants\":null}],\"branchIds\":[]}"));
    }

    [Fact]
    public async Task Price_legs_stay_separate_from_display_price_sized_and_unsized()
    {
        var (menu, product) = await SetupAsync(basePrice: 100m);
        var service = Service();
        var group = (await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Choose a drink", null, true, 1, 1))).Value!;
        await service.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("Cola", PriceDelta: 50m));
        await service.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("Water", PriceDelta: 30m));
        var item = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(product.Id))).Value!;
        // Unsized + mandatory drink (cheapest +30): the builder leg is the
        // base alone; display adds the mandatory minimum.
        Assert.Equal(100m, item.ResolvedPrice);
        Assert.Equal(130m, item.DisplayPrice);
        Assert.False(item.HasVariants);
        Assert.Null(item.VariantFromPrice);

        await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Regular", Price: 200m));
        await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Large", Price: 300m));
        var detail = (await service.GetMenuAsync(menu.Id)).Value!;
        var sized = Assert.Single(detail.Items);
        // Sized: leg unchanged, display = variant min 200 + mandatory 30.
        Assert.Equal(100m, sized.ResolvedPrice);
        Assert.Equal(230m, sized.DisplayPrice);
        Assert.True(sized.HasVariants);
        Assert.Equal(200m, sized.VariantFromPrice);

        await service.PublishMenuAsync(menu.Id);
        var publicMenu = await Resolver().GetPublicMenuAsync("al-noor");
        var projected = Assert.Single(Assert.Single(publicMenu!.Sections).Items);
        Assert.Equal(100m, projected.Price);
        Assert.Equal(230m, projected.DisplayPrice);
        Assert.Equal(new[] { 200m, 300m },
            projected.Variants.Select(v => v.Price).OrderBy(v => v).ToArray());
        var staff = await service.GetStaffPublishedMenuAsync();
        var staffItem = Assert.Single(Assert.Single(staff.Value!.Sections).Items);
        Assert.Equal(100m, staffItem.Price);
        Assert.Equal(230m, staffItem.DisplayPrice);
    }

    [Fact]
    public async Task Unsized_mandatory_item_keeps_leg_and_display_apart_on_public_and_staff()
    {
        var (menu, product) = await SetupAsync(basePrice: 100m);
        var service = Service();
        var group = (await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Choose a drink", null, true, 1, 1))).Value!;
        await service.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("Cola", PriceDelta: 50m));
        await service.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("Water", PriceDelta: 30m));
        await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id));
        await service.PublishMenuAsync(menu.Id);

        var projected = Assert.Single(Assert.Single(
            (await Resolver().GetPublicMenuAsync("al-noor"))!.Sections).Items);
        Assert.Equal(100m, projected.Price);
        Assert.Equal(130m, projected.DisplayPrice);
        var staffItem = Assert.Single(Assert.Single(
            (await service.GetStaffPublishedMenuAsync()).Value!.Sections).Items);
        Assert.Equal(100m, staffItem.Price);
        Assert.Equal(130m, staffItem.DisplayPrice);
    }

    [Fact]
    public async Task Variant_only_mandatory_item_has_null_leg_and_variant_plus_mandatory_display()
    {
        var (menu, product) = await SetupAsync(basePrice: null);
        var service = Service();
        await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Small", Price: 250m));
        await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Large", Price: 400m));
        var group = (await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Choose a drink", null, true, 1, 1))).Value!;
        await service.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("Water", PriceDelta: 30m));
        var item = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(product.Id))).Value!;
        // Builder: no base leg at all, display = min variant 250 + 30.
        Assert.Null(item.ResolvedPrice);
        Assert.Equal(280m, item.DisplayPrice);
        Assert.True(item.HasVariants);
        Assert.Equal(250m, item.VariantFromPrice);

        var published = await service.PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess, published.Failure?.Message);
        var projected = Assert.Single(Assert.Single(
            (await Resolver().GetPublicMenuAsync("al-noor"))!.Sections).Items);
        Assert.Null(projected.Price);
        Assert.Equal(280m, projected.DisplayPrice);
        Assert.Equal(new[] { 250m, 400m },
            projected.Variants.Select(v => v.Price).OrderBy(v => v).ToArray());
        var staffItem = Assert.Single(Assert.Single(
            (await service.GetStaffPublishedMenuAsync()).Value!.Sections).Items);
        Assert.Null(staffItem.Price);
        Assert.Equal(280m, staffItem.DisplayPrice);
    }

    // ---- P6: import -----------------------------------------------------------

    [Fact]
    public async Task Import_confirm_reports_existing_variant_and_group_price_changes_not_applied()
    {
        var (_, product) = await SetupAsync();
        var service = Service();
        await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Large", Price: 500m));
        var group = (await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Extras", null, false, 0, 2))).Value!;
        await service.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("Cheese", PriceDelta: 10m));

        var staged = (await service.StageImportRowsAsync(new StageCatalogImportRowsRequest("sheet",
            new[]
            {
                new StageCatalogImportRowDto(null, null, "Chicken Burger", null, null, 450m, false,
                    new[]
                    {
                        new CatalogImportVariantCandidateDto("Large", 600m),
                        new CatalogImportVariantCandidateDto("Family", 900m),
                    },
                    ModifierGroups: new[]
                    {
                        new CatalogImportModifierGroupSpecDto("Extras", null, false, 0, 2, 0,
                            new[] { new CatalogImportModifierSpecDto("Cheese", null, 99m) })
                    }),
            }))).Value!;
        var row = Assert.Single(staged.Rows);
        var edited = await service.UpdateImportRowAsync(staged.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest(null, "Chicken Burger", null, null, 450m,
                CatalogImportRowResolution.UpdateMatched, AcceptVariants: true,
                ModifierGroups: row.ModifierGroups));
        Assert.True(edited.IsSuccess, edited.Failure?.Message);

        var confirmed = await service.ConfirmImportAsync(staged.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);
        Assert.NotNull(confirmed.Value!.Details);
        Assert.Contains(confirmed.Value.Details!, d => d.Contains("Large") && d.Contains("not applied"));
        Assert.Contains(confirmed.Value.Details!, d => d.Contains("Extras") && d.Contains("not changed"));
        Assert.Contains(confirmed.Value.Details!, d => d.Contains("Cheese") && d.Contains("not applied"));
        // The new size WAS created; the existing one kept its price.
        var detail = (await service.GetProductDetailAsync(product.Id)).Value!;
        Assert.Equal(500m, detail.Variants.Single(v => v.Name == "Large").Price);
        Assert.Equal(900m, detail.Variants.Single(v => v.Name == "Family").Price);
    }

    [Fact]
    public async Task Import_staging_warns_on_duplicates_and_confirm_reports_skips()
    {
        await SetupAsync();
        var service = Service();
        var staged = (await service.StageImportRowsAsync(new StageCatalogImportRowsRequest("sheet",
            new[]
            {
                new StageCatalogImportRowDto(null, null, "New Dish", null, null, 100m, false,
                    new[]
                    {
                        new CatalogImportVariantCandidateDto("Large", 200m),
                        new CatalogImportVariantCandidateDto("large", 210m),
                    },
                    ModifierGroups: new[]
                    {
                        new CatalogImportModifierGroupSpecDto("Extras", null, false, 0, 1, 0,
                            new[] { new CatalogImportModifierSpecDto("Cheese", null, 10m) }),
                        new CatalogImportModifierGroupSpecDto("extras", null, false, 0, 1, 1,
                            new[] { new CatalogImportModifierSpecDto("Sauce", null, 5m) }),
                    }),
            }))).Value!;
        var row = Assert.Single(staged.Rows);
        Assert.NotNull(row.Warnings);
        Assert.Contains(row.Warnings!, w => w.Contains("Large"));
        Assert.Contains(row.Warnings!, w => w.Contains("Extras"));

        await service.UpdateImportRowAsync(staged.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest(null, "New Dish", null, null, 100m,
                CatalogImportRowResolution.AddNew, AcceptVariants: true,
                ModifierGroups: row.ModifierGroups));
        var confirmed = await service.ConfirmImportAsync(staged.Session.Id, new ConfirmCatalogImportRequest());
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Message);
        Assert.Contains(confirmed.Value!.Details!, d => d.Contains("large") && d.Contains("already exists"));
        Assert.Contains(confirmed.Value.Details!, d => d.Contains("extras") && d.Contains("not changed"));
    }

    [Fact]
    public async Task Csv_import_reverses_formula_neutralization_on_every_cell()
    {
        await SetupAsync();
        var service = Service();
        var csv = "Section,Product,Urdu Name,Description,Price,'-Large\n"
            + "'=Burgers,'=Burger,'@urdu,'+tasty,100,200\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var staged = (await service.StageImportAsync(stream, "menu.csv")).Value!;
        var row = Assert.Single(staged.Rows);
        Assert.Equal("=Burgers", row.SectionName);
        Assert.Equal("=Burger", row.ProductName);
        Assert.Equal("@urdu", row.NameUrdu);
        Assert.Equal("+tasty", row.Description);
        Assert.Equal("-Large", Assert.Single(row.VariantCandidates).ColumnName);
    }

    [Fact]
    public async Task Import_row_edit_rejects_undefined_resolution_and_is_audited()
    {
        await SetupAsync();
        var service = Service();
        var staged = (await service.StageImportRowsAsync(new StageCatalogImportRowsRequest("sheet",
            new[] { new StageCatalogImportRowDto(null, null, "Dish", null, null, 100m, false, null) }))).Value!;
        var row = Assert.Single(staged.Rows);

        var undefined = await service.UpdateImportRowAsync(staged.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest(null, "Dish", null, null, 100m,
                (CatalogImportRowResolution)99, AcceptVariants: false));
        Assert.False(undefined.IsSuccess);
        Assert.Equal("catalog.validation", undefined.Failure!.Code);
        Assert.False(new UpdateCatalogImportRowRequestValidator().Validate(
            new UpdateCatalogImportRowRequest(null, "Dish", null, null, 100m,
                (CatalogImportRowResolution)99, false)).IsValid);

        var edited = await service.UpdateImportRowAsync(staged.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest(null, "Dish", null, null, 120m,
                CatalogImportRowResolution.AddNew, AcceptVariants: false));
        Assert.True(edited.IsSuccess);
        Assert.Equal(1, await AuditCountAsync("catalog.import_row_updated"));
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .SingleAsync(x => x.Operation == "catalog.import_row_updated");
        Assert.Contains("100.00 -> 120.00", audit.Reason);
    }

    [Fact]
    public async Task Import_edit_and_discard_refuse_while_confirm_claim_held()
    {
        await SetupAsync();
        var service = Service();
        var staged = (await service.StageImportRowsAsync(new StageCatalogImportRowsRequest("sheet",
            new[] { new StageCatalogImportRowDto(null, null, "Dish", null, null, 100m, false, null) }))).Value!;
        var row = Assert.Single(staged.Rows);
        // Simulate an in-flight confirm holding the claim.
        var session = await _db.ImportSessions.IgnoreQueryFilters().SingleAsync();
        session.ConfirmationKey = Guid.NewGuid();
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var edit = await service.UpdateImportRowAsync(staged.Session.Id, row.Id,
            new UpdateCatalogImportRowRequest(null, "Dish", null, null, 120m,
                CatalogImportRowResolution.AddNew, false));
        Assert.False(edit.IsSuccess);
        Assert.Equal("catalog.import_confirm_in_progress", edit.Failure!.Code);
        var discard = await service.DiscardImportAsync(staged.Session.Id);
        Assert.False(discard.IsSuccess);
        Assert.Equal("catalog.import_confirm_in_progress", discard.Failure!.Code);
    }

    [Fact]
    public async Task Discard_is_audited_and_blocks_confirm()
    {
        await SetupAsync();
        var service = Service();
        var staged = (await service.StageImportRowsAsync(new StageCatalogImportRowsRequest("sheet",
            new[] { new StageCatalogImportRowDto(null, null, "Dish", null, null, 100m, false, null) }))).Value!;
        Assert.True((await service.DiscardImportAsync(staged.Session.Id)).IsSuccess);
        Assert.Equal(1, await AuditCountAsync("catalog.import_discarded"));
        var confirm = await service.ConfirmImportAsync(staged.Session.Id, new ConfirmCatalogImportRequest());
        Assert.False(confirm.IsSuccess);
    }

    // ---- P7: stamps, search, uniqueness, audit --------------------------------

    [Fact]
    public async Task Branch_override_and_menu_action_stamps_are_validated_when_supplied()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        var branch = _stores.AddBranch(_tenantId, _storeId);
        var item = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(product.Id))).Value!;
        var set = (await service.SetBranchOverrideAsync(menu.Id, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(500m))).Value!;
        Assert.NotNull(set.ConcurrencyStamp);

        var staleReplace = await service.SetBranchOverrideAsync(menu.Id, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(550m, ConcurrencyStamp: Guid.NewGuid()));
        Assert.Equal(409, staleReplace.Failure!.HttpStatus);
        var replaced = await service.SetBranchOverrideAsync(menu.Id, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(550m, ConcurrencyStamp: set.ConcurrencyStamp));
        Assert.True(replaced.IsSuccess);

        var staleClear = await service.ClearBranchOverrideAsync(
            menu.Id, item.Id, branch.BranchId, Guid.NewGuid());
        Assert.Equal(409, staleClear.Failure!.HttpStatus);
        Assert.True((await service.ClearBranchOverrideAsync(
            menu.Id, item.Id, branch.BranchId, replaced.Value!.ConcurrencyStamp)).IsSuccess);

        var staleBranches = await service.SetMenuBranchesAsync(menu.Id,
            new SetCatalogMenuBranchesRequest(Array.Empty<Guid>(), Guid.NewGuid()));
        Assert.Equal(409, staleBranches.Failure!.HttpStatus);
        var stalePublish = await service.PublishMenuAsync(menu.Id, Guid.NewGuid());
        Assert.Equal(409, stalePublish.Failure!.HttpStatus);
        Assert.True((await service.PublishMenuAsync(menu.Id)).IsSuccess);
        var staleUnpublish = await service.UnpublishMenuAsync(menu.Id, Guid.NewGuid());
        Assert.Equal(409, staleUnpublish.Failure!.HttpStatus);

        var second = (await service.CreateMenuAsync(new CreateCatalogMenuRequest("Old"))).Value!;
        var staleArchive = await service.ArchiveMenuAsync(second.Id, Guid.NewGuid());
        Assert.Equal(409, staleArchive.Failure!.HttpStatus);
    }

    [Fact]
    public async Task Search_and_name_uniqueness_are_case_insensitive()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        Assert.Single((await service.ListProductsAsync(1, 20, "chicken")).Items);
        Assert.Single((await service.ListProductsAsync(1, 20, "CHICKEN BURGER")).Items);
        Assert.NotEmpty((await service.ListMenusAsync(1, 20, "menu")).Items);

        await service.CreateSectionAsync(menu.Id, new CreateCatalogMenuSectionRequest("Burgers"));
        var duplicateSection = await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("burgers"));
        Assert.False(duplicateSection.IsSuccess);
        Assert.Equal("catalog.section_name_taken", duplicateSection.Failure!.Code);

        await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Large", Price: 650m));
        var duplicateVariant = await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("large", Price: 700m));
        Assert.False(duplicateVariant.IsSuccess);
    }

    [Fact]
    public async Task Export_is_audited_and_carries_the_base_price_leg()
    {
        var (menu, product) = await SetupAsync(basePrice: 100m);
        var service = Service();
        await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Regular", Price: 300m));
        await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id));

        var exported = await service.ExportMenuCsvAsync(menu.Id);
        Assert.True(exported.IsSuccess);
        var text = Encoding.UTF8.GetString(exported.Value!.Content);
        // Price column is the base leg (100), variant column the size price.
        Assert.Contains("100", text);
        Assert.DoesNotContain(",300,PKR", text);
        Assert.Contains("300", text);
        Assert.Equal(1, await AuditCountAsync("catalog.menu_exported"));
    }

    [Fact]
    public async Task Price_audit_reasons_carry_old_to_new_values()
    {
        var (_, product) = await SetupAsync();
        var service = Service();
        await service.UpdateProductAsync(product.Id, new UpdateCatalogProductRequest(
            "Chicken Burger", null, null, null, null, 475m, "PKR"));
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .SingleAsync(x => x.Operation == "catalog.product_price_changed");
        Assert.Contains("450.00 -> 475.00", audit.Reason);
    }

    [Fact]
    public async Task Resolver_ignores_snapshot_of_another_tenant()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        await service.AddMenuItemAsync(menu.Id, new CreateCatalogMenuItemRequest(product.Id));
        await service.PublishMenuAsync(menu.Id);
        Assert.NotNull(await Resolver().GetPublicMenuAsync("al-noor"));

        var snapshot = await _db.PublishedMenus.IgnoreQueryFilters().SingleAsync();
        snapshot.TenantId = Guid.NewGuid();
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.Null(await Resolver().GetPublicMenuAsync("al-noor"));
    }

    [Fact]
    public async Task Identical_branch_assignment_and_override_are_no_ops()
    {
        var (menu, product) = await SetupAsync();
        var service = Service();
        var branch = _stores.AddBranch(_tenantId, _storeId);
        var item = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(product.Id))).Value!;
        await service.SetBranchOverrideAsync(menu.Id, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(500m));
        await service.PublishMenuAsync(menu.Id);
        var auditsBefore = await AuditCountAsync();

        await service.SetBranchOverrideAsync(menu.Id, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(500m));
        await service.SetMenuBranchesAsync(menu.Id,
            new SetCatalogMenuBranchesRequest(Array.Empty<Guid>()));
        Assert.Equal(auditsBefore, await AuditCountAsync());
        var detail = (await service.GetMenuAsync(menu.Id)).Value!;
        Assert.False(detail.Menu.HasUnpublishedChanges);
    }
}
