using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Phase 2 PERF-02: the published-snapshot content cache. The cache key is
/// tenant+store+snapshot id and snapshots are immutable, so republish
/// (new snapshot row + pointer flip) invalidates by construction, while
/// visibility/entitlement are re-checked fresh on every read and branch
/// projection is applied per request from the branch-agnostic document.
/// </summary>
public sealed class CatalogPublishedCacheTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeEntitlementReader _entitlements = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public CatalogPublishedCacheTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); _cache.Dispose(); }

    private CatalogResolver Resolver() => new(_db, _lookup, _entitlements, _stores, cache: _cache);

    private Task<CatalogScenario> BuildAsync() => CatalogSeed.BuildAsync(
        _db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus, publish: true);

    [Fact]
    public async Task Warm_cache_serves_without_reloading_the_snapshot_blob()
    {
        await BuildAsync();
        var first = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.NotNull(first);

        // Remove the snapshot row: a cache-miss read would now find no
        // usable snapshot and answer null. The warm read still serves —
        // proving the blob is not re-loaded (one candidate query only).
        await _db.PublishedMenus.IgnoreQueryFilters().ExecuteDeleteAsync();
        _db.ChangeTracker.Clear();
        var second = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.NotNull(second);
        Assert.Equal(first!.PublishedVersion, second!.PublishedVersion);
        Assert.Equal(
            first.Sections.SelectMany(s => s.Items).Select(i => i.Name),
            second.Sections.SelectMany(s => s.Items).Select(i => i.Name));
    }

    [Fact]
    public async Task Republish_serves_the_new_snapshot_never_the_cached_old_one()
    {
        var scenario = await BuildAsync();
        var first = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.Contains(first!.Sections.SelectMany(s => s.Items), i => i.Name == "Chicken Burger");

        // Republish: new snapshot row (renamed item) + pointer flip, v2.
        // The item names a REAL product, as publish writes it: since
        // permanent deletion (2026-12-16) a snapshot item whose product
        // no longer exists reads as deleted and leaves the display.
        var zinger = (await CatalogSeed.CreateProductAsync(scenario.Service,
            new CreateCatalogProductRequest("Zinger Burger", BasePrice: 550m))).Value!;
        var content = new CatalogPublishedContent(2,
            Array.Empty<CatalogPublishedSection>(),
            new[]
            {
                new CatalogPublishedItem(scenario.BurgerItemId, zinger.Id, "Zinger Burger",
                    null, null, ItemPrice: 550m, ProductBasePrice: null, Currency: "PKR",
                    IsAvailable: true, DineIn: true, Takeaway: true, WhatsAppOrdering: true,
                    Delivery: true, Variants: Array.Empty<CatalogPublishedVariant>(),
                    ModifierGroups: Array.Empty<CatalogPublishedModifierGroup>(),
                    BranchOverrides: Array.Empty<CatalogPublishedBranchOverride>())
            },
            Array.Empty<Guid>());
        await CatalogSeed.SeedSnapshotAsync(_db, scenario.TenantId, scenario.StoreId,
            scenario.MenuId, content, _time, _actor, version: 2);
        _db.ChangeTracker.Clear();

        var second = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.NotNull(second);
        Assert.Equal(2, second!.PublishedVersion);
        Assert.Contains(second.Sections.SelectMany(s => s.Items), i => i.Name == "Zinger Burger");
        Assert.DoesNotContain(second.Sections.SelectMany(s => s.Items), i => i.Name == "Chicken Burger");
    }

    [Fact]
    public async Task Entitlement_revocation_stops_serving_despite_a_warm_cache()
    {
        await BuildAsync();
        Assert.NotNull(await Resolver().GetPublicMenuAsync("al-noor"));

        _entitlements.Granted = false;
        Assert.Null(await Resolver().GetPublicMenuAsync("al-noor"));
    }

    [Fact]
    public async Task Branch_projection_is_applied_per_request_from_the_cached_document()
    {
        await BuildAsync();
        // Warm the cache with the store-wide read first.
        var storeWide = await Resolver().GetPublicMenuAsync("al-noor");
        var storeFries = storeWide!.Sections.SelectMany(s => s.Items).Single(i => i.Name == "Fries");
        Assert.Equal(200m, storeFries.Price);

        // Branch "main" carries a 500 override; branch "second" hides fries.
        var main = await Resolver().GetPublicBranchMenuAsync("al-noor", "main");
        Assert.Equal(500m, main!.Sections.SelectMany(s => s.Items).Single(i => i.Name == "Fries").Price);
        var second = await Resolver().GetPublicBranchMenuAsync("al-noor", "second");
        Assert.DoesNotContain(second!.Sections.SelectMany(s => s.Items), i => i.Name == "Fries");
    }

    [Fact]
    public async Task Validator_returns_the_snapshot_payload_from_the_pricing_read()
    {
        var scenario = await BuildAsync();
        var result = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            scenario.TenantId, scenario.StoreId, scenario.BranchB, CatalogChannel.Takeaway,
            new[]
            {
                new CatalogOrderLineRequest(scenario.BurgerItemId, scenario.LargeVariantId,
                    new[] { scenario.CheeseId, scenario.ColaId }, 2)
            }));
        Assert.True(result.IsValid, result.FailureCode);
        Assert.Equal(1, result.PublishedVersion);
        var line = Assert.Single(result.Lines);
        Assert.Equal("Chicken Burger", line.ProductName);
        Assert.Equal("Large", line.VariantName);
        Assert.NotNull(line.Modifiers);
        Assert.Equal(new[] { "Extra Cheese", "Cola" },
            line.Modifiers!.Select(m => m.ModifierName).ToArray());
        Assert.Equal(new[] { 80m, 60m }, line.Modifiers.Select(m => m.PriceDelta).ToArray());
        // Unit = variant 650 + cheese 80 + cola 60; deltas sum into the price.
        Assert.Equal(790m, line.UnitPrice);
    }

    [Fact]
    public void Published_menu_cache_is_bounded_and_over_limit_entries_are_not_retained()
    {
        // Review R1-03/R3-02: the production cache instance (dedicated,
        // keyed — not the shared security-cache singleton) carries a
        // SizeLimit sized for the 1 GiB container, and entries declare
        // their estimated Size, so menu memory is bounded by eviction /
        // non-retention instead of pinning until expiry.
        using var cache = (MemoryCache)CatalogServiceCollectionExtensions.CreatePublishedMenuCache();
        Assert.Equal(CatalogServiceCollectionExtensions.PublishedMenuCacheSizeLimitBytes,
            128L * 1024 * 1024);

        cache.Set("small", "menu", new MemoryCacheEntryOptions
        {
            Size = 1024,
            Priority = CacheItemPriority.Low,
        });
        Assert.True(cache.TryGetValue("small", out string? small));
        Assert.Equal("menu", small);

        cache.Set("oversized", "menu", new MemoryCacheEntryOptions
        {
            Size = CatalogServiceCollectionExtensions.PublishedMenuCacheSizeLimitBytes + 1,
            Priority = CacheItemPriority.Low,
        });
        Assert.False(cache.TryGetValue("oversized", out _));
    }
}
