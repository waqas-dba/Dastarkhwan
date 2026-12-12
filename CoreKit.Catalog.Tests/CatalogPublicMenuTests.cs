using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// The anonymous published menu (CAT-09): visibility composes Store's public
/// lookup ∧ the store.digital_menu entitlement ∧ a published snapshot, every
/// failure answering the same null; prices resolve per read context (branch
/// overrides applied); the snapshot — never the draft — is what is served.
/// COMPILE-VERIFIED ONLY in the authoring sandbox — first executed verdict is CI.
/// </summary>
public sealed class CatalogPublicMenuTests : IDisposable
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

    public CatalogPublicMenuTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogResolver Resolver() => new(_db, _lookup, _entitlements, _stores);

    private async Task<CatalogScenario> BuildAsync(bool entitled = true, bool publish = true)
    {
        var scenario = await CatalogSeed.BuildAsync(
            _db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus, publish);
        if (entitled)
            _entitlements.GrantBoolean(scenario.TenantId, StoreFeatureKeys.DigitalMenu);
        return scenario;
    }

    [Fact]
    public async Task The_public_menu_serves_the_snapshot_with_resolved_prices()
    {
        await BuildAsync();

        var menu = await Resolver().GetPublicMenuAsync("al-noor");

        Assert.NotNull(menu);
        Assert.Equal("Al Noor", menu!.StoreName);
        Assert.Null(menu.BranchCode);
        Assert.Equal(1, menu.PublishedVersion);
        var burgers = Assert.Single(menu.Sections, s => s.Name == "Burgers");
        var burger = Assert.Single(burgers.Items);
        Assert.Equal("Chicken Burger", burger.Name);
        // PRICE-LEG SEPARATION: Price is the base leg alone (450, no
        // variant minimum, no mandatory extras); DisplayPrice is the
        // cheapest chargeable unit — sized Large 650 + mandatory Cola 60.
        Assert.Equal(450m, burger.Price);
        Assert.Equal(710m, burger.DisplayPrice);
        Assert.Equal("PKR", burger.Currency);
        var variant = Assert.Single(burger.Variants);
        Assert.Equal(650m, variant.Price);
        Assert.Equal(2, burger.ModifierGroups.Count);
        // The unsectioned fries lead the menu in a null-named section.
        var unsectioned = Assert.Single(menu.Sections, s => s.Name is null);
        var friesItem = Assert.Single(unsectioned.Items);
        Assert.Equal(200m, friesItem.Price);
        Assert.Equal(200m, friesItem.DisplayPrice);
    }

    [Fact]
    public async Task The_branch_menu_applies_that_branchs_price_overrides()
    {
        await BuildAsync();

        var menu = await Resolver().GetPublicBranchMenuAsync("al-noor", "main");

        Assert.NotNull(menu);
        Assert.Equal("main", menu!.BranchCode);
        var burger = Assert.Single(Assert.Single(menu.Sections, s => s.Name == "Burgers").Items);
        // PRICE-LEG SEPARATION at a branch: Price is the branch leg
        // (override 500 outranks the 450 base, frozen in this legacy
        // snapshot); DisplayPrice still composes from the size checkout
        // charges (650) plus the mandatory drink (60).
        Assert.Equal(500m, burger.Price);
        Assert.Equal(710m, burger.DisplayPrice);
        var fries = Assert.Single(Assert.Single(menu.Sections, s => s.Name is null).Items);
        Assert.Equal(500m, fries.Price);
        Assert.Equal(500m, fries.DisplayPrice);
    }

    [Fact]
    public async Task A_variant_only_priced_item_appears_with_its_variant_prices_and_from_price()
    {
        // F-1 (D-078): the sized-drink pattern — the product carries NO base
        // price and the placement no price; the item is priced ONLY by its
        // variants. Publish validation accepts that leg and the order
        // validator can sell it, so the public menu must SHOW it (before the
        // fix, the projection dropped it silently because no BASE price
        // resolved).
        var scenario = await BuildAsync(publish: false);
        var service = scenario.Service;
        var drink = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Mint Margarita", BasePrice: null))).Value!;
        var small = (await service.CreateVariantAsync(drink.Id,
            new CreateCatalogVariantRequest("Small", Price: 250m))).Value!;
        var large = (await service.CreateVariantAsync(drink.Id,
            new CreateCatalogVariantRequest("Large", Price: 400m))).Value!;
        var item = (await service.AddMenuItemAsync(scenario.MenuId,
            new CreateCatalogMenuItemRequest(drink.Id))).Value!;

        var content = new CatalogPublishedContent(1,
            Array.Empty<CatalogPublishedSection>(),
            new[]
            {
                new CatalogPublishedItem(
                    item.Id, drink.Id, "Mint Margarita", null, null, null, null,
                    ItemPrice: null, ProductBasePrice: null, Currency: "PKR",
                    IsAvailable: true, DineIn: true, Takeaway: true,
                    WhatsAppOrdering: true, Delivery: true,
                    Variants: new[]
                    {
                        new CatalogPublishedVariant(small.Id, "Small", null, 250m),
                        new CatalogPublishedVariant(large.Id, "Large", null, 400m)
                    },
                    ModifierGroups: Array.Empty<CatalogPublishedModifierGroup>(),
                    BranchOverrides: Array.Empty<CatalogPublishedBranchOverride>())
            },
            Array.Empty<Guid>());
        await CatalogSeed.SeedSnapshotAsync(_db, scenario.TenantId, scenario.StoreId,
            scenario.MenuId, content, _time, _actor);

        var menu = await Resolver().GetPublicMenuAsync("al-noor");

        Assert.NotNull(menu);
        var projected = Assert.Single(Assert.Single(menu!.Sections).Items);
        Assert.Equal("Mint Margarita", projected.Name);
        // Variant-only: the base leg is honestly null; DisplayPrice is the
        // LOWEST variant price (the "from" price)…
        Assert.Null(projected.Price);
        Assert.Equal(250m, projected.DisplayPrice);
        // …and every variant leg is exposed at its own exact price.
        Assert.Equal(new[] { 250m, 400m },
            projected.Variants.Select(v => v.Price).ToArray());
    }

    [Fact]
    public async Task An_item_with_no_price_leg_at_all_is_absent_while_a_base_priced_sibling_shows()
    {
        // The other half of the F-1 rule: visibility requires at least one
        // price leg. An item with no base price, no placement price and no
        // variants stays excluded; a base-priced sibling is unaffected.
        var scenario = await BuildAsync(publish: false);
        var service = scenario.Service;
        var priced = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Loaded Fries", BasePrice: 200m))).Value!;
        var unpriced = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Mystery Dish", BasePrice: null))).Value!;
        var pricedItem = (await service.AddMenuItemAsync(scenario.MenuId,
            new CreateCatalogMenuItemRequest(priced.Id))).Value!;
        var unpricedItem = (await service.AddMenuItemAsync(scenario.MenuId,
            new CreateCatalogMenuItemRequest(unpriced.Id))).Value!;

        static CatalogPublishedItem Frozen(Guid itemId, Guid productId, string name, decimal? basePrice)
            => new(itemId, productId, name, null, null, null, null,
                ItemPrice: null, ProductBasePrice: basePrice, Currency: "PKR",
                IsAvailable: true, DineIn: true, Takeaway: true,
                WhatsAppOrdering: true, Delivery: true,
                Variants: Array.Empty<CatalogPublishedVariant>(),
                ModifierGroups: Array.Empty<CatalogPublishedModifierGroup>(),
                BranchOverrides: Array.Empty<CatalogPublishedBranchOverride>());

        var content = new CatalogPublishedContent(1,
            Array.Empty<CatalogPublishedSection>(),
            new[]
            {
                Frozen(pricedItem.Id, priced.Id, "Loaded Fries", 200m),
                Frozen(unpricedItem.Id, unpriced.Id, "Mystery Dish", null)
            },
            Array.Empty<Guid>());
        await CatalogSeed.SeedSnapshotAsync(_db, scenario.TenantId, scenario.StoreId,
            scenario.MenuId, content, _time, _actor);

        var menu = await Resolver().GetPublicMenuAsync("al-noor");

        Assert.NotNull(menu);
        var shown = Assert.Single(Assert.Single(menu!.Sections).Items);
        Assert.Equal("Loaded Fries", shown.Name);
        Assert.Equal(200m, shown.Price);
        Assert.Equal(200m, shown.DisplayPrice);
    }

    [Fact]
    public async Task Without_the_digital_menu_entitlement_the_menu_is_the_generic_null()
    {
        await BuildAsync(entitled: false);

        Assert.Null(await Resolver().GetPublicMenuAsync("al-noor"));
        Assert.Null(await Resolver().GetPublicBranchMenuAsync("al-noor", "main"));
    }

    [Fact]
    public async Task Hidden_stores_unknown_slugs_and_unpublished_menus_are_all_the_same_null()
    {
        await BuildAsync();

        Assert.Null(await Resolver().GetPublicMenuAsync("no-such-store"));
        Assert.Null(await Resolver().GetPublicMenuAsync(null));
        Assert.Null(await Resolver().GetPublicBranchMenuAsync("al-noor", "no-such-branch"));

        // A second store, entitled and visible, but with NOTHING published.
        var other = Guid.NewGuid();
        _tenant.Id = other;
        var store2 = _stores.AddStore(other);
        _lookup.AddStore(other, store2.StoreId, "second-store", "Second");
        _entitlements.GrantBoolean(other, StoreFeatureKeys.DigitalMenu);
        Assert.Null(await Resolver().GetPublicMenuAsync("second-store"));
    }

    [Fact]
    public async Task Draft_edits_after_the_snapshot_never_leak_into_the_public_menu()
    {
        var scenario = await BuildAsync();
        // Reprice the product in the DRAFT after publication: the snapshot froze the size price.
        var updated = await scenario.Service.UpdateProductAsync(
            await ProductIdOfBurgerAsync(scenario),
            new UpdateCatalogProductRequest("Chicken Burger", "چکن برگر", null, null, null, 999m, "PKR"));
        Assert.True(updated.IsSuccess);

        var menu = await Resolver().GetPublicMenuAsync("al-noor");
        var burger = Assert.Single(Assert.Single(menu!.Sections, s => s.Name == "Burgers").Items);
        // Frozen legs: base 450; display = size 650 + mandatory drink 60.
        Assert.Equal(450m, burger.Price);
        Assert.Equal(710m, burger.DisplayPrice);
    }

    private async Task<Guid> ProductIdOfBurgerAsync(CatalogScenario scenario)
    {
        var page = await scenario.Service.ListProductsAsync(1, 20, "Chicken Burger");
        return page.Items.Single().Id;
    }
}
