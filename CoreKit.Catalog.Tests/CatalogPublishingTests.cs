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
/// Publishing (CAT-12, D-076 decision 5): validate → freeze → flip, atomically.
/// The snapshot is immutable, publication never touches the draft revision, and
/// archiving a published menu retires its snapshot from every read surface.
/// End-to-end here means service + resolver on one context — the publish these
/// tests perform is the real operation (no seeded snapshots).
/// COMPILE-VERIFIED ONLY in the authoring sandbox — first executed verdict is CI.
/// </summary>
public sealed class CatalogPublishingTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogPublishingTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service()
    {
        var accessor = new TestHttpContextAccessor(_actor);
        return new CatalogService(_db, _tenant, accessor, _time, _stores,
            new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus, branches: _stores, entitlements: new FakeEntitlementReader());
    }

    private CatalogResolver Resolver() => new(_db, _lookup, _entitlements, _stores);

    /// <summary>A tenant + store with one priced product placed on the default menu.</summary>
    private async Task<(Guid TenantId, CatalogMenuDto Menu, CatalogProductDto Product)> SetupAsync(
        decimal? basePrice = 450m)
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        _lookup.AddStore(tenantId, store.StoreId, "al-noor", "Al Noor");
        _entitlements.GrantBoolean(tenantId, StoreFeatureKeys.DigitalMenu);
        var service = Service();
        var product = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: basePrice))).Value!;
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        await CatalogSeed.AddItemAsync(service, menu.Id, new CreateCatalogMenuItemRequest(product.Id));
        return (tenantId, menu, product);
    }

    [Fact]
    public async Task Publish_with_a_zero_priced_variant_succeeds_but_warns()
    {
        // N-19: a zero-priced variant counts as a price leg, so the item
        // publishes — but the result must carry a warning distinguishing
        // "genuinely free" from "price not yet entered". The warning never
        // blocks the publish.
        var (_, menu, product) = await SetupAsync(basePrice: null);
        var service = Service();
        await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Free Sample", Price: 0m));
        await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Regular", Price: 300m));

        var published = await service.PublishMenuAsync(menu.Id);

        Assert.True(published.IsSuccess);
        var warning = Assert.Single(published.Warnings);
        Assert.Contains("Chicken Burger", warning);
        Assert.Contains("Free Sample", warning);
        Assert.Contains("priced at 0", warning);
    }

    [Fact]
    public async Task Publish_warnings_ride_the_dto_the_http_response_serializes()
    {
        // D-146B: ToHttp dropped result.Warnings, so the operator never saw
        // the zero-price warning. The DTO field is the wire channel.
        var (_, menu, _) = await SetupAsync(basePrice: 0m);
        var published = await Service().PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess);
        var warning = Assert.Single(published.Value!.Warnings!);
        Assert.Contains("priced at 0", warning);
        // Ordinary reads do not carry stale warnings.
        var detail = await Service().GetMenuAsync(menu.Id);
        Assert.Null(detail.Value!.Menu.Warnings);
    }

    [Fact]
    public async Task Unpublish_takes_the_menu_offline_and_republish_continues_versions()
    {
        var (_, menu, _) = await SetupAsync();
        var service = Service();
        await service.PublishMenuAsync(menu.Id);
        Assert.NotNull(await Resolver().GetPublicMenuAsync("al-noor"));

        var unpublished = await service.UnpublishMenuAsync(menu.Id);
        Assert.True(unpublished.IsSuccess);
        Assert.False(unpublished.Value!.IsPublished);
        Assert.Null(unpublished.Value.PublishedAtUtc);
        // Version history is kept, not reset.
        Assert.Equal(1, unpublished.Value.PublishedVersion);
        Assert.Null(await Resolver().GetPublicMenuAsync("al-noor"));
        // Idempotent.
        Assert.True((await service.UnpublishMenuAsync(menu.Id)).IsSuccess);

        var republished = await service.PublishMenuAsync(menu.Id);
        Assert.True(republished.IsSuccess);
        Assert.Equal(2, republished.Value!.PublishedVersion);
        Assert.NotNull(await Resolver().GetPublicMenuAsync("al-noor"));
    }

    [Fact]
    public async Task Menus_containing_a_product_lists_exactly_its_placements()
    {
        var (_, menu, product) = await SetupAsync();
        var service = Service();
        var second = (await service.CreateMenuAsync(new CreateCatalogMenuRequest("Breakfast"))).Value!;
        await CatalogSeed.AddItemAsync(service, second.Id, new CreateCatalogMenuItemRequest(product.Id));
        await service.CreateMenuAsync(new CreateCatalogMenuRequest("Empty"));

        var containing = await service.ListMenusContainingProductAsync(product.Id);
        Assert.True(containing.IsSuccess);
        Assert.Equal(new[] { menu.Id, second.Id }, containing.Value!.Select(m => m.Id).ToArray());

        var missing = await service.ListMenusContainingProductAsync(Guid.NewGuid());
        Assert.False(missing.IsSuccess);
        Assert.Equal("catalog.not_found", missing.Failure!.Code);
    }

    [Fact]
    public async Task Stale_concurrency_stamp_refuses_a_full_replace_update()
    {
        var (_, menu, product) = await SetupAsync();
        var service = Service();
        var detail = await service.GetMenuAsync(menu.Id);
        var item = Assert.Single(detail.Value!.Items);
        Assert.NotNull(item.ConcurrencyStamp);

        // Another editor saves first (stamp rotates)…
        var first = await service.UpdateProductAsync(product.Id, new UpdateCatalogProductRequest("Chicken Burger", null, null, 475m, "PKR", ConcurrencyStamp: product.ConcurrencyStamp));
        Assert.True(first.IsSuccess);
        // …the stale editor's full replace is refused, not silently applied.
        var stale = await service.UpdateProductAsync(product.Id, new UpdateCatalogProductRequest("Stale Name", null, null, 100m, "PKR", ConcurrencyStamp: product.ConcurrencyStamp));
        Assert.False(stale.IsSuccess);
        Assert.Equal("catalog.concurrency_conflict", stale.Failure!.Code);
        Assert.Equal(409, stale.Failure.HttpStatus);
        var current = await service.GetProductAsync(product.Id);
        Assert.Equal(475m, current.Value!.BasePrice);

        // Item placements carry the same guard.
        var staleItem = await service.UpdateMenuItemAsync(menu.Id, item.Id,
            new UpdateCatalogMenuItemRequest(item.SectionId, 1m, null, 0, true, true, true, true, true, ConcurrencyStamp: Guid.NewGuid()));
        Assert.False(staleItem.IsSuccess);
        Assert.Equal("catalog.concurrency_conflict", staleItem.Failure!.Code);
        // Legacy callers (no stamp) still save.
        var legacy = await service.UpdateMenuItemAsync(menu.Id, item.Id,
            new UpdateCatalogMenuItemRequest(item.SectionId, 460m, null, 0, true, true, true, true, true));
        Assert.True(legacy.IsSuccess);
    }

    [Fact]
    public async Task Publish_with_only_priced_legs_carries_no_warnings()
    {
        var (_, menu, _) = await SetupAsync();

        var published = await Service().PublishMenuAsync(menu.Id);

        Assert.True(published.IsSuccess);
        Assert.Empty(published.Warnings);
    }

    [Fact]
    public async Task Publish_freezes_the_menu_and_the_public_surface_serves_it()
    {
        var (_, menu, _) = await SetupAsync();
        var service = Service();

        var published = await service.PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess);
        Assert.True(published.Value!.IsPublished);
        Assert.Equal(1, published.Value.PublishedVersion);
        Assert.NotNull(published.Value.PublishedAtUtc);
        // The snapshot captured the current draft revision: nothing unpublished.
        Assert.False(published.Value.HasUnpublishedChanges);

        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .SingleAsync(x => x.Operation == "catalog.menu_published");
        Assert.Equal(menu.Id.ToString("N"), audit.EntityId);

        var publicMenu = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.NotNull(publicMenu);
        var item = Assert.Single(Assert.Single(publicMenu!.Sections).Items);
        Assert.Equal(450m, item.Price);
    }

    [Fact]
    public async Task A_variant_only_priced_menu_publishes_and_every_surface_agrees()
    {
        // F-1 (D-078) end-to-end through the REAL publish: a product priced
        // ONLY by its variants (no base price, no placement price) publishes
        // (validation counts the variant leg), APPEARS on the public menu
        // (the projection shows it at its lowest variant price), and sells
        // through the order validator at the variant's price — one visibility
        // rule across all three surfaces.
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        _lookup.AddStore(tenantId, store.StoreId, "al-noor", "Al Noor");
        _entitlements.GrantBoolean(tenantId, StoreFeatureKeys.DigitalMenu);
        var service = Service();
        var drink = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Mint Margarita", BasePrice: null))).Value!;
        var regular = (await service.CreateVariantAsync(drink.Id,
            new CreateCatalogVariantRequest("Regular", Price: 300m))).Value!;
        await service.CreateVariantAsync(drink.Id,
            new CreateCatalogVariantRequest("Large", Price: 450m));
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var item = (await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(drink.Id))).Value!;

        var published = await service.PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess);

        var publicMenu = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.NotNull(publicMenu);
        var projected = Assert.Single(Assert.Single(publicMenu!.Sections).Items);
        Assert.Equal("Mint Margarita", projected.Name);
        // Price-leg separation: variant-only => null base leg, display is
        // the lowest variant price.
        Assert.Null(projected.Price);
        Assert.Equal(300m, projected.DisplayPrice);
        Assert.Equal(2, projected.Variants.Count);

        var validation = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            tenantId, store.StoreId, null, CatalogChannel.DineIn,
            new[] { new CatalogOrderLineRequest(item.Id, regular.Id, Array.Empty<Guid>(), 2) }));
        Assert.True(validation.IsValid);
        Assert.Equal(300m, Assert.Single(validation.Lines).UnitPrice);
        Assert.Equal(600m, validation.Total);
    }

    [Fact]
    public async Task List_menus_reports_publication_state_for_the_whole_page()
    {
        // F-5 parity (D-078): the list path batch-loads the page's snapshot
        // source versions in one query — its DTOs must derive IsPublished and
        // HasUnpublishedChanges exactly as the single-menu path does, for
        // every row on the page.
        var (_, menu, product) = await SetupAsync();
        var service = Service();
        var second = (await service.CreateMenuAsync(new CreateCatalogMenuRequest("Breakfast"))).Value!;
        var fries = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Fries", BasePrice: 200m))).Value!;
        await CatalogSeed.AddItemAsync(service, second.Id, new CreateCatalogMenuItemRequest(fries.Id));

        await service.PublishMenuAsync(menu.Id);
        await service.PublishMenuAsync(second.Id);
        // Edit the first menu's product AFTER publishing: unpublished changes
        // on that menu only.
        await service.UpdateProductAsync(product.Id, new UpdateCatalogProductRequest("Chicken Burger", null, null, 475m, "PKR"));

        var page = (await service.ListMenusAsync(1, 20)).Value!;
        Assert.Equal(2, page.TotalCount);
        var first = page.Items.Single(m => m.Id == menu.Id);
        Assert.True(first.IsPublished);
        Assert.True(first.HasUnpublishedChanges);
        var other = page.Items.Single(m => m.Id == second.Id);
        Assert.True(other.IsPublished);
        Assert.False(other.HasUnpublishedChanges);
        // The single-menu read agrees with the list row.
        var single = await service.GetMenuAsync(menu.Id);
        Assert.Equal(first.HasUnpublishedChanges, single.Value!.Menu.HasUnpublishedChanges);
    }

    [Fact]
    public async Task Draft_edits_after_publish_are_unpublished_changes_until_republished()
    {
        var (_, menu, product) = await SetupAsync();
        var service = Service();
        await service.PublishMenuAsync(menu.Id);

        // Edit the draft: the menu now differs from its snapshot…
        await service.UpdateProductAsync(product.Id, new UpdateCatalogProductRequest("Chicken Burger", null, null, 475m, "PKR"));
        var detail = await service.GetMenuAsync(menu.Id);
        Assert.True(detail.Value!.Menu.HasUnpublishedChanges);
        // …while customers still see the frozen 450.
        var publicMenu = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.Equal(450m, Assert.Single(Assert.Single(publicMenu!.Sections).Items).Price);

        // Republish: a NEW snapshot row (the first is immutable history) and
        // the pointer flips to version 2 with the new price.
        var republished = await service.PublishMenuAsync(menu.Id);
        Assert.True(republished.IsSuccess);
        Assert.Equal(2, republished.Value!.PublishedVersion);
        Assert.False(republished.Value.HasUnpublishedChanges);
        Assert.Equal(2, await _db.PublishedMenus.IgnoreQueryFilters().CountAsync());
        publicMenu = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.Equal(475m, Assert.Single(Assert.Single(publicMenu!.Sections).Items).Price);
        Assert.Equal(2, publicMenu.PublishedVersion);
    }

    [Fact]
    public async Task Publish_rejects_an_empty_menu_and_an_unpriceable_item_together()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        var service = Service();
        var menu = (await service.GetDefaultMenuAsync()).Value!;

        var empty = await service.PublishMenuAsync(menu.Id);
        Assert.False(empty.IsSuccess);
        Assert.Equal("catalog.publish_validation_failed", empty.Failure!.Code);
        Assert.Equal(422, empty.Failure.HttpStatus);

        // An item with no price anywhere (no base, no item price, no variants).
        var priceless = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Mystery Dish", BasePrice: null))).Value!;
        await CatalogSeed.AddItemAsync(service, menu.Id, new CreateCatalogMenuItemRequest(priceless.Id));
        var unpriceable = await service.PublishMenuAsync(menu.Id);
        Assert.False(unpriceable.IsSuccess);
        Assert.Equal("catalog.publish_validation_failed", unpriceable.Failure!.Code);
        Assert.Contains("no price", unpriceable.Failure.Message, StringComparison.OrdinalIgnoreCase);
        // Nothing was published by the failed attempts.
        Assert.Equal(0, await _db.PublishedMenus.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Publish_rejects_an_unsatisfiable_modifier_group()
    {
        var (_, menu, product) = await SetupAsync();
        var service = Service();
        // A group demanding 2 selections that offers only 1 active choice can
        // never be satisfied by a customer — publishing it would break ordering.
        var group = (await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Pick two sauces", true, 2, 2))).Value!;
        await service.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("Garlic", PriceDelta: 0m));

        var result = await service.PublishMenuAsync(menu.Id);
        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.publish_validation_failed", result.Failure!.Code);
        Assert.Contains("Pick two sauces", result.Failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Publish_excludes_inactive_products_and_sections_from_the_snapshot()
    {
        var (_, menu, _) = await SetupAsync();
        var service = Service();
        var hidden = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Secret Dish", BasePrice: 300m))).Value!;
        var section = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Hidden Section"))).Value!;
        await CatalogSeed.AddItemAsync(service, menu.Id, new CreateCatalogMenuItemRequest(hidden.Id, section.Id));
        await service.DeactivateProductAsync(hidden.Id);

        var published = await service.PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess);
        var publicMenu = await Resolver().GetPublicMenuAsync("al-noor");
        var names = publicMenu!.Sections.SelectMany(s => s.Items).Select(i => i.Name).ToArray();
        Assert.Equal(new[] { "Chicken Burger" }, names);
    }

    [Fact]
    public async Task Archiving_a_published_menu_retires_its_snapshot_from_every_surface()
    {
        var (tenantId, menu, _) = await SetupAsync();
        var service = Service();
        // The default menu cannot be archived — publish a second menu instead.
        var seasonal = (await service.CreateMenuAsync(new CreateCatalogMenuRequest("Seasonal"))).Value!;
        var product = (await service.ListProductsAsync(1, 20, null)).Value!.Items[0];
        await CatalogSeed.AddItemAsync(service, seasonal.Id, new CreateCatalogMenuItemRequest(product.Id));
        await service.PublishMenuAsync(seasonal.Id);
        // While published and Draft, the seasonal menu IS the public menu
        // (the default menu was never published)…
        Assert.NotNull(await Resolver().GetPublicMenuAsync("al-noor"));
        await service.ArchiveMenuAsync(seasonal.Id);
        // …and archiving retires it from the public surface too.
        Assert.Null(await Resolver().GetPublicMenuAsync("al-noor"));

        // The archived menu's snapshot no longer validates orders either.
        var validation = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            tenantId, (await _db.Menus.IgnoreQueryFilters().SingleAsync(x => x.Id == seasonal.Id)).StoreId,
            null, CatalogChannel.DineIn,
            new[] { new CatalogOrderLineRequest(Guid.NewGuid(), null, Array.Empty<Guid>(), 1) }));
        Assert.False(validation.IsValid);
        Assert.Equal("catalog.menu_not_published", validation.FailureCode);
    }

    [Fact]
    public async Task Publishing_an_archived_menu_is_a_conflict()
    {
        var (_, _, _) = await SetupAsync();
        var service = Service();
        var menu = (await service.CreateMenuAsync(new CreateCatalogMenuRequest("Old"))).Value!;
        await service.ArchiveMenuAsync(menu.Id);

        var result = await service.PublishMenuAsync(menu.Id);
        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.menu_archived", result.Failure!.Code);
    }
}
