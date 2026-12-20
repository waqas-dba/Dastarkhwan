using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Branch price/availability resolution end-to-end (overhaul D3, D-143):
/// ONE shared published menu for all branches; per branch an item may carry
/// a different price (override) and/or be not sold there, falling back to
/// the shared price otherwise. The scenario: branch A ("main") sells
/// everything at shared prices; branch B ("second") sells the biryani at an
/// override price and does not sell the kebab at all. Every customer/staff
/// surface reads the same two authorities — the public-menu projection and
/// the order validator (the one pricing funnel guest, staff and table
/// placements all pass through) — so both are pinned here, including the
/// channel-menu order-code trap: a ?channel=Delivery menu excludes the
/// dine-in-only starter, and the codes it mints must still name the dish
/// the customer saw, at that branch's effective price.
/// </summary>
public sealed class CatalogBranchResolutionTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogBranchResolutionTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogResolver Resolver() => new(_db, _lookup, _entitlements, _stores);

    private sealed record Scenario(
        CatalogScenario Seed, Guid KebabItemId, Guid PizzaItemId)
    {
        // Seed naming: BranchB is the "main" branch, BranchC the "second".
        public Guid BranchA => Seed.BranchB;
        public Guid BranchB => Seed.BranchC;
        public Guid StarterItemId => Seed.FriesItemId;
        public Guid BiryaniItemId => Seed.BurgerItemId;
    }

    private async Task<Scenario> BuildAsync()
    {
        var seed = await CatalogSeed.BuildAsync(
            _db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus, publish: false);
        _entitlements.GrantBoolean(seed.TenantId, StoreFeatureKeys.DigitalMenu);

        async Task<Guid> AddItemAsync(string name, decimal price)
        {
            var product = (await CatalogSeed.CreateProductAsync(seed.Service,
                new CreateCatalogProductRequest(name, BasePrice: price))).Value!;
            var item = (await CatalogSeed.AddItemAsync(seed.Service, seed.MenuId,
                new CreateCatalogMenuItemRequest(product.Id))).Value!;
            return item.Id;
        }

        var scenario = new Scenario(seed,
            await AddItemAsync("Seekh Kebab", 600m),
            await AddItemAsync("Sized Pizza", 700m));
        await PublishAsync(scenario, branchIds: Array.Empty<Guid>(), version: 1);
        return scenario;
    }

    /// <summary>The shared menu, frozen as publish would write it: starter
    /// (dine-in only, leads the projection), biryani (shared 400, branch-B
    /// override 550, optional raita +50), kebab (shared 600, not sold at
    /// branch B), sized pizza (base 700, branch-B override 800, Large
    /// variant 900, cheese +80).</summary>
    private async Task PublishAsync(Scenario s, Guid[] branchIds, int version)
    {
        // Snapshot items name the REAL product behind each placement, as
        // publish writes them: since permanent deletion (2026-12-16) a
        // snapshot item whose product no longer exists reads as deleted
        // (absent from display, refused at validation), so an invented
        // product id would freeze a menu of deleted foods.
        var itemIds = new[]
            { s.StarterItemId, s.BiryaniItemId, s.KebabItemId, s.PizzaItemId };
        var productIds = await _db.MenuItems.IgnoreQueryFilters()
            .Where(x => itemIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.ProductId);

        CatalogPublishedItem Item(
            Guid itemId, string name, decimal? itemPrice, decimal? basePrice,
            bool delivery = true,
            CatalogPublishedVariant[]? variants = null,
            CatalogPublishedModifierGroup[]? groups = null,
            CatalogPublishedBranchOverride[]? overrides = null)
            => new(itemId, productIds[itemId], name, null, null,
                itemPrice, basePrice, "PKR",
                IsAvailable: true, DineIn: true, Takeaway: true,
                WhatsAppOrdering: true, Delivery: delivery,
                variants ?? Array.Empty<CatalogPublishedVariant>(),
                groups ?? Array.Empty<CatalogPublishedModifierGroup>(),
                overrides ?? Array.Empty<CatalogPublishedBranchOverride>());

        CatalogPublishedModifierGroup Extras(decimal delta) => new(
            Guid.NewGuid(), "Extras", false, 0, 1,
            new[] { new CatalogPublishedModifier(s.Seed.CheeseId, "Extra", delta) });

        var content = new CatalogPublishedContent(
            SourceDraftVersion: version,
            Sections: Array.Empty<CatalogPublishedSection>(),
            UnsectionedItems: new[]
            {
                Item(s.StarterItemId, "Dine-In Starter", 300m, null, delivery: false),
                Item(s.BiryaniItemId, "Chicken Biryani", 400m, null,
                    groups: new[] { Extras(50m) },
                    overrides: new[] { new CatalogPublishedBranchOverride(s.BranchB, 550m, true) }),
                Item(s.KebabItemId, "Seekh Kebab", 600m, null,
                    overrides: new[] { new CatalogPublishedBranchOverride(s.BranchB, null, false) }),
                Item(s.PizzaItemId, "Sized Pizza", null, 700m,
                    variants: new[]
                    {
                        new CatalogPublishedVariant(s.Seed.LargeVariantId, "Large", 900m)
                    },
                    groups: new[] { Extras(80m) },
                    overrides: new[] { new CatalogPublishedBranchOverride(s.BranchB, 800m, true) })
            },
            BranchIds: branchIds);
        await CatalogSeed.SeedSnapshotAsync(
            _db, s.Seed.TenantId, s.Seed.StoreId, s.Seed.MenuId, content, _time, _actor, version);
    }

    private static CatalogPublicMenuItemDto[] Items(CatalogPublicMenuDto menu)
        => menu.Sections.SelectMany(x => x.Items).ToArray();

    private Task<CatalogOrderValidationResult> ValidateAsync(
        Scenario s, Guid branchId, CatalogChannel channel, params CatalogOrderLineRequest[] lines)
        => Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            s.Seed.TenantId, s.Seed.StoreId, branchId, channel, lines));

    [Fact]
    public async Task Branch_menus_show_shared_price_at_A_override_at_B_and_hide_not_sold_at_B()
    {
        await BuildAsync();
        var resolver = Resolver();

        var menuA = await resolver.GetPublicBranchMenuAsync("al-noor", "main");
        Assert.NotNull(menuA);
        Assert.Equal(
            new[] { "Dine-In Starter", "Chicken Biryani", "Seekh Kebab", "Sized Pizza" },
            Items(menuA!).Select(i => i.Name).ToArray());
        Assert.Equal(400m, Items(menuA!).Single(i => i.Name == "Chicken Biryani").Price);
        Assert.Equal(600m, Items(menuA!).Single(i => i.Name == "Seekh Kebab").Price);

        var menuB = await resolver.GetPublicBranchMenuAsync("al-noor", "second");
        Assert.NotNull(menuB);
        // Not sold at B: absent (the D-076(4) contract — the public menu
        // carries only orderable items, no sold-out flag).
        Assert.Equal(
            new[] { "Dine-In Starter", "Chicken Biryani", "Sized Pizza" },
            Items(menuB!).Select(i => i.Name).ToArray());
        Assert.Equal(550m, Items(menuB!).Single(i => i.Name == "Chicken Biryani").Price);
        // No override on the starter: the shared price stands at B too.
        Assert.Equal(300m, Items(menuB!).Single(i => i.Name == "Dine-In Starter").Price);
    }

    [Fact]
    public async Task Orders_charge_the_branch_effective_price_and_reject_not_sold_items()
    {
        var s = await BuildAsync();

        // Biryani + raita: shared 400+50 at A, override 550+50 at B — the
        // modifier delta adds exactly once on top of the effective base.
        var atA = await ValidateAsync(s, s.BranchA, CatalogChannel.Takeaway,
            new CatalogOrderLineRequest(s.BiryaniItemId, null, new[] { s.Seed.CheeseId }, 1));
        Assert.True(atA.IsValid, atA.FailureCode);
        Assert.Equal(450m, Assert.Single(atA.Lines).UnitPrice);

        var atB = await ValidateAsync(s, s.BranchB, CatalogChannel.Delivery,
            new CatalogOrderLineRequest(s.BiryaniItemId, null, new[] { s.Seed.CheeseId }, 2));
        Assert.True(atB.IsValid, atB.FailureCode);
        Assert.Equal(600m, Assert.Single(atB.Lines).UnitPrice);
        Assert.Equal(1200m, atB.Total);

        // The dine-in (table) channel prices through the same override.
        var dineInB = await ValidateAsync(s, s.BranchB, CatalogChannel.DineIn,
            new CatalogOrderLineRequest(s.BiryaniItemId, null, Array.Empty<Guid>(), 1));
        Assert.True(dineInB.IsValid, dineInB.FailureCode);
        Assert.Equal(550m, Assert.Single(dineInB.Lines).UnitPrice);

        // Not sold at B: rejected, never silently accepted at the shared
        // price; A is unaffected.
        var kebabB = await ValidateAsync(s, s.BranchB, CatalogChannel.Takeaway,
            new CatalogOrderLineRequest(s.KebabItemId, null, Array.Empty<Guid>(), 1));
        Assert.False(kebabB.IsValid);
        Assert.Equal("catalog.item_unavailable", kebabB.FailureCode);

        var kebabA = await ValidateAsync(s, s.BranchA, CatalogChannel.Takeaway,
            new CatalogOrderLineRequest(s.KebabItemId, null, Array.Empty<Guid>(), 1));
        Assert.True(kebabA.IsValid, kebabA.FailureCode);
        Assert.Equal(600m, Assert.Single(kebabA.Lines).UnitPrice);
    }

    [Fact]
    public async Task Channel_menu_codes_name_the_same_dish_and_charge_the_branch_price()
    {
        var s = await BuildAsync();
        var resolver = Resolver();

        // The Delivery menu at B excludes the dine-in-only starter (and the
        // not-sold kebab), shifting every later position in the filtered
        // view. The biryani's code must be its channel-agnostic address —
        // identical on the unfiltered menu and at branch A — or placement
        // would resolve it to the starter.
        var deliveryB = await resolver.GetPublicBranchMenuAsync(
            "al-noor", "second", CatalogChannel.Delivery);
        Assert.NotNull(deliveryB);
        Assert.Equal(new[] { "Chicken Biryani", "Sized Pizza" },
            Items(deliveryB!).Select(i => i.Name).ToArray());
        var biryani = Items(deliveryB!).Single(i => i.Name == "Chicken Biryani");
        Assert.Equal("1-0.1", biryani.OrderCode);
        Assert.Equal(550m, biryani.Price);

        var agnosticB = await resolver.GetPublicBranchMenuAsync("al-noor", "second");
        Assert.Equal(biryani.OrderCode,
            Items(agnosticB!).Single(i => i.Name == "Chicken Biryani").OrderCode);
        var deliveryA = await resolver.GetPublicBranchMenuAsync(
            "al-noor", "main", CatalogChannel.Delivery);
        Assert.Equal(biryani.OrderCode,
            Items(deliveryA!).Single(i => i.Name == "Chicken Biryani").OrderCode);

        // Ordering exactly what the Delivery menu issued — item code plus
        // its modifier code — resolves to the biryani (not the starter the
        // filtered position would have named) and charges B's price.
        var raita = Assert.Single(Assert.Single(biryani.ModifierGroups).Modifiers);
        var resolution = await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
            s.Seed.TenantId, s.Seed.StoreId, s.BranchB,
            new[]
            {
                new CatalogPublicOrderLineRequest(
                    biryani.OrderCode, null, new[] { raita.OrderCode }, 1)
            }));
        Assert.True(resolution.IsResolved, resolution.FailureCode);
        Assert.Equal(s.BiryaniItemId, Assert.Single(resolution.Lines).MenuItemId);

        var validation = await ValidateAsync(
            s, s.BranchB, CatalogChannel.Delivery, resolution.Lines.ToArray());
        Assert.True(validation.IsValid, validation.FailureCode);
        Assert.Equal(600m, Assert.Single(validation.Lines).UnitPrice);
    }

    [Fact]
    public async Task A_menu_not_assigned_to_the_branch_neither_shows_nor_sells_there()
    {
        var s = await BuildAsync();
        var resolver = Resolver();

        // Republish the same menu assigned to branch A only.
        await PublishAsync(s, branchIds: new[] { s.BranchA }, version: 2);

        Assert.Null(await resolver.GetPublicBranchMenuAsync("al-noor", "second"));
        Assert.NotNull(await resolver.GetPublicBranchMenuAsync("al-noor", "main"));

        var atB = await ValidateAsync(s, s.BranchB, CatalogChannel.Takeaway,
            new CatalogOrderLineRequest(s.BiryaniItemId, null, Array.Empty<Guid>(), 1));
        Assert.False(atB.IsValid);
        Assert.Equal("catalog.menu_not_assigned", atB.FailureCode);

        var resolutionB = await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
            s.Seed.TenantId, s.Seed.StoreId, s.BranchB,
            new[] { new CatalogPublicOrderLineRequest("2-0.1", null, Array.Empty<string>(), 1) }));
        Assert.False(resolutionB.IsResolved);

        var atA = await ValidateAsync(s, s.BranchA, CatalogChannel.Takeaway,
            new CatalogOrderLineRequest(s.BiryaniItemId, null, Array.Empty<Guid>(), 1));
        Assert.True(atA.IsValid, atA.FailureCode);
        Assert.Equal(400m, Assert.Single(atA.Lines).UnitPrice);
    }

    [Fact]
    public async Task Variant_price_replaces_the_overridden_base_and_modifiers_add_once()
    {
        var s = await BuildAsync();

        // D-076(2): a variant's absolute price replaces the resolved base
        // entirely — branch B's 800 override neither replaces the Large
        // variant's 900 nor stacks onto it; cheese adds its 80 once. Both
        // branches therefore charge 980 for Large + cheese.
        foreach (var branch in new[] { s.BranchA, s.BranchB })
        {
            var result = await ValidateAsync(s, branch, CatalogChannel.Takeaway,
                new CatalogOrderLineRequest(s.PizzaItemId, s.Seed.LargeVariantId,
                    new[] { s.Seed.CheeseId }, 1));
            Assert.True(result.IsValid, result.FailureCode);
            Assert.Equal(980m, Assert.Single(result.Lines).UnitPrice);
        }
    }
}
