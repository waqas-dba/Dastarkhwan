using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>The table-token menu (table ordering, 2026-12-16): the
/// same published-menu payload as the public branch menu, addressed
/// by the trusted table context instead of the slug — public
/// visibility is bypassed (a non-public store's seated guests still
/// order), the digital-menu entitlement leg still applies.
/// COMPILE-VERIFIED ONLY in the sandbox (no dotnet); first executed
/// verdict is CI.</summary>
public sealed class CatalogTableTokenMenuTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogTableTokenMenuTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Token_menu_serves_a_non_public_store_but_keeps_the_digital_menu_leg()
    {
        var scenario = await CatalogSeed.BuildAsync(
            _db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus, publish: true);
        _entitlements.GrantBoolean(scenario.TenantId, StoreFeatureKeys.DigitalMenu);

        // A lookup that knows no public store at all: the public menu
        // is the generic null, the token menu still serves.
        var resolver = new CatalogResolver(_db, new FakeStorePublicLookup(), _entitlements, _stores);
        Assert.Null(await resolver.GetPublicBranchMenuAsync("al-noor", "main", CatalogChannel.DineIn));

        var menu = await resolver.GetTableTokenMenuAsync(
            scenario.TenantId, scenario.StoreId, "Al Noor",
            scenario.BranchB, "main", "Main Branch");
        Assert.NotNull(menu);
        Assert.Equal("Al Noor", menu!.StoreName);
        Assert.Equal("main", menu.BranchCode);
        Assert.Contains(menu.Sections.SelectMany(s => s.Items), i => i.Name == "Chicken Burger");

        // Digital menu not entitled: the same generic null.
        var unentitled = new CatalogResolver(
            _db, new FakeStorePublicLookup(), new FakeSubscriptionEntitlementReader(), _stores);
        Assert.Null(await unentitled.GetTableTokenMenuAsync(
            scenario.TenantId, scenario.StoreId, "Al Noor",
            scenario.BranchB, "main", "Main Branch"));
    }
}
