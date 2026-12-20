using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Sold-out visibility on the public menu (GloriaFood mission 2026-12-13):
/// an item whose PUBLISHED item-level leg is unavailable is projected with
/// IsAvailable=false (greyed "Sold out") instead of vanishing, while
/// channel-off, branch-off (not sold at that branch) and no-price items
/// stay absent exactly as before. Orderable items keep their order codes
/// bit-for-bit (sold-out items carry x-marked display codes outside the
/// orderable address space), and placement still refuses a sold-out item
/// fail-closed on both the code path and the Guid validator path. The
/// snapshot is seeded directly, as the publish operation would freeze it —
/// availability shown is the published leg, never a draft edit.
/// </summary>
public sealed class CatalogPublicMenuSoldOutTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    // Frozen placement identities (snapshot-only; no draft placements
    // needed). The PRODUCTS behind them are real rows, created in
    // BuildAsync: since permanent deletion (2026-12-16) a snapshot item
    // whose product no longer exists reads as deleted (absent from
    // display, refused at validation), so publish-shaped seeds must name
    // products that exist — sold-out is the published item leg, not a
    // missing product.
    private readonly Guid _karahiId = Guid.NewGuid();       // sold out, priced
    private readonly Guid _burgerId = Guid.NewGuid();       // available
    private readonly Guid _branchOffId = Guid.NewGuid();    // not sold at main
    private readonly Guid _deliveryOffId = Guid.NewGuid();  // sold out, no delivery
    private readonly Dictionary<string, Guid> _productIds = new();

    public CatalogPublicMenuSoldOutTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); _cache.Dispose(); }

    private CatalogResolver Resolver() => new(_db, _lookup, _entitlements, _stores, cache: _cache);

    private CatalogPublishedItem Frozen(
        Guid itemId, string name, decimal? price, bool isAvailable,
        bool delivery = true, params CatalogPublishedBranchOverride[] overrides)
        => new(itemId, _productIds[name], name, null, null,
            ItemPrice: price, ProductBasePrice: null, Currency: "PKR",
            IsAvailable: isAvailable, DineIn: true, Takeaway: true,
            WhatsAppOrdering: true, Delivery: delivery,
            Variants: Array.Empty<CatalogPublishedVariant>(),
            ModifierGroups: Array.Empty<CatalogPublishedModifierGroup>(),
            BranchOverrides: overrides);

    private async Task<CatalogScenario> BuildAsync()
    {
        var scenario = await CatalogSeed.BuildAsync(
            _db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus, publish: false);
        _entitlements.GrantBoolean(scenario.TenantId, StoreFeatureKeys.DigitalMenu);

        // Real products behind every frozen item (see _productIds note).
        // The snapshot price legs stay exactly as frozen below; the live
        // product rows only have to exist and be active.
        foreach (var name in new[]
                 {
                     "Chicken Karahi", "Chicken Burger", "Branch Fries",
                     "Unpriced Sold Out", "Unpriced Available",
                     "Takeaway Platter", "Sold Out Special", "Fries"
                 })
        {
            var product = (await CatalogSeed.CreateProductAsync(scenario.Service,
                new CreateCatalogProductRequest(name, BasePrice: 100m))).Value!;
            _productIds[name] = product.Id;
        }

        var content = new CatalogPublishedContent(1,
            new[]
            {
                new CatalogPublishedSection(Guid.NewGuid(), "Mains", 0, new[]
                {
                    Frozen(_karahiId, "Chicken Karahi", 900m, isAvailable: false),
                    Frozen(_burgerId, "Chicken Burger", 450m, isAvailable: true),
                    Frozen(_branchOffId, "Branch Fries", 200m, isAvailable: true,
                        overrides: new CatalogPublishedBranchOverride(scenario.BranchB, null, false)),
                    Frozen(Guid.NewGuid(), "Unpriced Sold Out", null, isAvailable: false),
                    Frozen(Guid.NewGuid(), "Unpriced Available", null, isAvailable: true),
                    Frozen(_deliveryOffId, "Takeaway Platter", 300m, isAvailable: false, delivery: false)
                }),
                // A section whose ONLY item is sold out: it appears now
                // (greyed), where before the whole section vanished.
                new CatalogPublishedSection(Guid.NewGuid(), "Specials", 1, new[]
                {
                    Frozen(Guid.NewGuid(), "Sold Out Special", 700m, isAvailable: false)
                })
            },
            new[] { Frozen(Guid.NewGuid(), "Fries", 200m, isAvailable: true) },
            Array.Empty<Guid>());
        await CatalogSeed.SeedSnapshotAsync(_db, scenario.TenantId, scenario.StoreId,
            scenario.MenuId, content, _time, _actor);
        return scenario;
    }

    private static CatalogPublicMenuItemDto[] Items(CatalogPublicMenuDto menu)
        => menu.Sections.SelectMany(s => s.Items).ToArray();

    [Fact]
    public async Task Sold_out_items_are_shown_flagged_and_orderable_codes_do_not_shift()
    {
        await BuildAsync();

        var menu = await Resolver().GetPublicBranchMenuAsync("al-noor", "main");

        Assert.NotNull(menu);
        var items = Items(menu!);
        Assert.Equal(
            new[] { "Fries", "Chicken Karahi", "Chicken Burger", "Takeaway Platter", "Sold Out Special" },
            items.Select(i => i.Name).ToArray());
        Assert.Equal(
            new[] { true, false, true, false, false },
            items.Select(i => i.IsAvailable).ToArray());
        // The sold-out card still carries its published price legs.
        var karahi = items[1];
        Assert.Equal(900m, karahi.Price);
        Assert.Equal(900m, karahi.DisplayPrice);
        // Orderable codes are exactly the pre-projection addresses
        // (unsectioned fries 0.0, burger the first orderable Mains item
        // 1.0) — the sold-out karahi ahead of the burger shifts nothing.
        Assert.Equal("1-0.0", items[0].OrderCode);
        Assert.Equal("1-1.0", items[2].OrderCode);
        // Sold-out items carry x-marked display codes (display-projection
        // positions), unique and outside the orderable address space.
        Assert.Equal("1-x1.0", karahi.OrderCode);
        Assert.Equal("1-x1.2", items[3].OrderCode);
        Assert.Equal("1-x2.0", items[4].OrderCode);
        // The sold-out-only section is present.
        Assert.Contains(menu.Sections, s => s.Name == "Specials");
    }

    [Fact]
    public async Task Branch_off_channel_off_and_no_price_items_stay_absent()
    {
        await BuildAsync();
        var resolver = Resolver();

        // Branch-off at main: absent (not greyed). No-price items: absent
        // sold out or not.
        var main = await resolver.GetPublicBranchMenuAsync("al-noor", "main");
        Assert.DoesNotContain(Items(main!), i => i.Name == "Branch Fries");
        Assert.DoesNotContain(Items(main!), i => i.Name.StartsWith("Unpriced", StringComparison.Ordinal));

        // The same item IS sold at the second branch and store-wide.
        var second = await resolver.GetPublicBranchMenuAsync("al-noor", "second");
        var branchFries = Assert.Single(Items(second!), i => i.Name == "Branch Fries");
        Assert.True(branchFries.IsAvailable);
        var storeWide = await resolver.GetPublicMenuAsync("al-noor");
        Assert.Contains(Items(storeWide!), i => i.Name == "Branch Fries" && i.IsAvailable);
        Assert.Contains(Items(storeWide!), i => i.Name == "Chicken Karahi" && !i.IsAvailable);

        // Channel-off stays absent in that channel's menu even when sold
        // out; the sold-out item offered on the channel stays, flagged,
        // with the same display code as the agnostic menu.
        var delivery = await resolver.GetPublicBranchMenuAsync(
            "al-noor", "main", CatalogChannel.Delivery);
        Assert.DoesNotContain(Items(delivery!), i => i.Name == "Takeaway Platter");
        var karahiDelivery = Assert.Single(Items(delivery!), i => i.Name == "Chicken Karahi");
        Assert.False(karahiDelivery.IsAvailable);
        Assert.Equal("1-x1.0", karahiDelivery.OrderCode);
        // The burger's orderable code is channel-stable (D-143).
        Assert.Equal("1-1.0",
            Assert.Single(Items(delivery!), i => i.Name == "Chicken Burger").OrderCode);

        var takeaway = await resolver.GetPublicBranchMenuAsync(
            "al-noor", "main", CatalogChannel.Takeaway);
        Assert.Contains(Items(takeaway!), i => i.Name == "Takeaway Platter" && !i.IsAvailable);
    }

    [Fact]
    public async Task Placement_still_refuses_sold_out_items_fail_closed()
    {
        var scenario = await BuildAsync();
        var resolver = Resolver();
        var menu = await resolver.GetPublicBranchMenuAsync("al-noor", "main");
        var karahi = Assert.Single(Items(menu!), i => i.Name == "Chicken Karahi");
        var burger = Assert.Single(Items(menu!), i => i.Name == "Chicken Burger");

        // Echoing the sold-out display code refuses — it is not an
        // orderable address and resolves to nothing.
        var soldOutResolution = await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
            scenario.TenantId, scenario.StoreId, scenario.BranchB,
            new[] { new CatalogPublicOrderLineRequest(karahi.OrderCode, null, Array.Empty<string>(), 1) }));
        Assert.False(soldOutResolution.IsResolved);
        Assert.Equal("catalog.order_code_invalid", soldOutResolution.FailureCode);

        // The Guid validator path (staff/session placement) refuses the
        // sold-out item, and the branch-off item at that branch, with the
        // existing availability failure.
        foreach (var itemId in new[] { _karahiId, _branchOffId })
        {
            var validation = await resolver.ValidateAsync(new CatalogOrderValidationRequest(
                scenario.TenantId, scenario.StoreId, scenario.BranchB, CatalogChannel.Takeaway,
                new[] { new CatalogOrderLineRequest(itemId, null, Array.Empty<Guid>(), 1) }));
            Assert.False(validation.IsValid);
            Assert.Equal("catalog.item_unavailable", validation.FailureCode);
        }

        // The available neighbour still resolves and prices normally.
        var resolution = await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
            scenario.TenantId, scenario.StoreId, scenario.BranchB,
            new[] { new CatalogPublicOrderLineRequest(burger.OrderCode, null, Array.Empty<string>(), 2) }));
        Assert.True(resolution.IsResolved, resolution.FailureCode);
        Assert.Equal(_burgerId, Assert.Single(resolution.Lines).MenuItemId);
        var priced = await resolver.ValidateAsync(new CatalogOrderValidationRequest(
            scenario.TenantId, scenario.StoreId, scenario.BranchB, CatalogChannel.Takeaway,
            resolution.Lines));
        Assert.True(priced.IsValid, priced.FailureCode);
        Assert.Equal(900m, priced.Total);
    }

    [Fact]
    public async Task Cached_snapshot_projects_sold_out_identically_and_republish_replaces_it()
    {
        var scenario = await BuildAsync();
        var resolver = Resolver();

        // Warm the snapshot cache, then read again: the projection is
        // per-request from the frozen document, so the cached read flags
        // sold-out items identically.
        var first = await resolver.GetPublicBranchMenuAsync("al-noor", "main");
        var second = await resolver.GetPublicBranchMenuAsync("al-noor", "main");
        Assert.Equal(
            Items(first!).Select(i => (i.Name, i.IsAvailable, i.OrderCode)),
            Items(second!).Select(i => (i.Name, i.IsAvailable, i.OrderCode)));

        // Republish with the karahi back on sale (new snapshot + version):
        // the cache key names the snapshot id, so the new content serves —
        // available, with a normal orderable code.
        var republished = new CatalogPublishedContent(2,
            Array.Empty<CatalogPublishedSection>(),
            new[] { Frozen(_karahiId, "Chicken Karahi", 900m, isAvailable: true) },
            Array.Empty<Guid>());
        await CatalogSeed.SeedSnapshotAsync(_db, scenario.TenantId, scenario.StoreId,
            scenario.MenuId, republished, _time, _actor, version: 2);

        var fresh = await resolver.GetPublicBranchMenuAsync("al-noor", "main");
        var karahi = Assert.Single(Items(fresh!));
        Assert.True(karahi.IsAvailable);
        Assert.Equal("2-0.0", karahi.OrderCode);
    }
}
