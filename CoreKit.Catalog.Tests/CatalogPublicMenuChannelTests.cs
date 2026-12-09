using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// The channel-filtered public menu (D-125, B-09): with a channel supplied,
/// the projection applies the same per-channel availability leg the order
/// validator composes — an item not offered on that channel is absent, so
/// the customer never browses items placement would refuse. Without a
/// channel the menu is the unchanged channel-agnostic display menu. The
/// seed scenario is built for this: the burger is offered on every channel,
/// the fries are NOT offered for Delivery (CatalogSeed).
/// </summary>
public sealed class CatalogPublicMenuChannelTests : IDisposable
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

    public CatalogPublicMenuChannelTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogResolver Resolver() => new(_db, _lookup, _entitlements, _stores);

    private async Task BuildAsync()
    {
        var scenario = await CatalogSeed.BuildAsync(
            _db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus, publish: true);
        _entitlements.GrantBoolean(scenario.TenantId, StoreFeatureKeys.DigitalMenu);
    }

    private static string[] ItemNames(CatalogPublicMenuDto menu)
        => menu.Sections.SelectMany(s => s.Items).Select(i => i.Name).ToArray();

    [Fact]
    public async Task Without_a_channel_the_menu_is_the_unchanged_display_menu()
    {
        await BuildAsync();

        var menu = await Resolver().GetPublicMenuAsync("al-noor");

        Assert.NotNull(menu);
        Assert.Equal(new[] { "Chicken Burger", "Fries" },
            ItemNames(menu!).OrderBy(n => n).ToArray());
    }

    [Fact]
    public async Task With_the_delivery_channel_the_fries_are_absent()
    {
        await BuildAsync();

        var menu = await Resolver().GetPublicMenuAsync("al-noor", CatalogChannel.Delivery);

        Assert.NotNull(menu);
        // The fries carry Delivery: false in the published snapshot; the
        // burger is offered for delivery and stays.
        Assert.Equal(new[] { "Chicken Burger" }, ItemNames(menu!));
    }

    [Fact]
    public async Task With_the_takeaway_channel_both_items_are_present()
    {
        await BuildAsync();

        var menu = await Resolver().GetPublicMenuAsync("al-noor", CatalogChannel.Takeaway);

        Assert.NotNull(menu);
        Assert.Equal(new[] { "Chicken Burger", "Fries" },
            ItemNames(menu!).OrderBy(n => n).ToArray());
    }

    [Fact]
    public async Task The_branch_menu_applies_the_channel_leg_too()
    {
        await BuildAsync();

        var menu = await Resolver().GetPublicBranchMenuAsync("al-noor", "main", CatalogChannel.Delivery);

        Assert.NotNull(menu);
        Assert.Equal(new[] { "Chicken Burger" }, ItemNames(menu!));
    }

    [Fact]
    public async Task The_branch_menu_without_a_channel_is_unchanged()
    {
        await BuildAsync();

        var menu = await Resolver().GetPublicBranchMenuAsync("al-noor", "main");

        Assert.NotNull(menu);
        Assert.Equal(new[] { "Chicken Burger", "Fries" },
            ItemNames(menu!).OrderBy(n => n).ToArray());
    }

    [Fact]
    public async Task An_undefined_channel_value_offers_nothing()
    {
        await BuildAsync();

        var menu = await Resolver().GetPublicMenuAsync("al-noor", (CatalogChannel)99);

        Assert.NotNull(menu);
        // The menu itself still resolves (the store is servable); it
        // simply contains no items — the validator's posture for an
        // undefined channel, mirrored.
        Assert.Empty(ItemNames(menu!));
    }
}
