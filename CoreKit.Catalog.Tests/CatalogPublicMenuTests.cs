using CoreKit.Catalog.Contracts;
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

    private CatalogResolver Resolver() => new(_db, _lookup, _entitlements);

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
        // No branch context: item price (null) falls through to the product base.
        Assert.Equal(450m, burger.Price);
        Assert.Equal("PKR", burger.Currency);
        var variant = Assert.Single(burger.Variants);
        Assert.Equal(650m, variant.Price);
        Assert.Equal(2, burger.ModifierGroups.Count);
        // The unsectioned fries lead the menu in a null-named section.
        var unsectioned = Assert.Single(menu.Sections, s => s.Name is null);
        Assert.Equal(200m, Assert.Single(unsectioned.Items).Price);
    }

    [Fact]
    public async Task The_branch_menu_applies_that_branchs_price_overrides()
    {
        await BuildAsync();

        var menu = await Resolver().GetPublicBranchMenuAsync("al-noor", "main");

        Assert.NotNull(menu);
        Assert.Equal("main", menu!.BranchCode);
        var burger = Assert.Single(Assert.Single(menu.Sections, s => s.Name == "Burgers").Items);
        // Branch B's override (500) outranks the product base (450).
        Assert.Equal(500m, burger.Price);
        var fries = Assert.Single(Assert.Single(menu.Sections, s => s.Name is null).Items);
        Assert.Equal(500m, fries.Price);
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
        // Reprice the product in the DRAFT after publication: the snapshot froze 450.
        var updated = await scenario.Service.UpdateProductAsync(
            await ProductIdOfBurgerAsync(scenario),
            new UpdateCatalogProductRequest("Chicken Burger", "چکن برگر", null, null, null, 999m, "PKR"));
        Assert.True(updated.IsSuccess);

        var menu = await Resolver().GetPublicMenuAsync("al-noor");
        var burger = Assert.Single(Assert.Single(menu!.Sections, s => s.Name == "Burgers").Items);
        Assert.Equal(450m, burger.Price);
    }

    private async Task<Guid> ProductIdOfBurgerAsync(CatalogScenario scenario)
    {
        var page = await scenario.Service.ListProductsAsync(1, 20, "Chicken Burger");
        return page.Items.Single().Id;
    }
}
