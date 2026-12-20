using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Catalog.Tests.Support;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// catalog.deals (owner 2026-12-20): creating a NEW deal (create,
/// convert, copy, publish a not-yet-live deal) requires the plan's
/// deals entitlement, fail closed. Existing deals are grandfathered —
/// view/edit/deactivate/delete and republishing an already-live deal
/// stay open after a downgrade. The digital-menu entitlement stays
/// granted throughout (DeniedKeys denies only catalog.deals).
/// </summary>
public sealed class CatalogDealsEntitlementGateTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();
    private readonly FakeEntitlementReader _entitlements = new();

    public CatalogDealsEntitlementGateTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _tenant.Id = Guid.NewGuid();
        _stores.AddStore(_tenant.Id!.Value);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service() => new(
        _db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
        new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus,
        branches: _stores, entitlements: _entitlements);

    private void DenyDeals() => _entitlements.DeniedKeys.Add(StoreFeatureKeys.CatalogDeals);
    private void GrantDeals() => _entitlements.DeniedKeys.Remove(StoreFeatureKeys.CatalogDeals);

    private async Task<(CatalogProductDto Burger, CatalogProductDto Drink)> ComponentsAsync()
    {
        var burger = (await CatalogSeed.CreateProductAsync(Service(),
            new CreateCatalogProductRequest("Burger", BasePrice: 500m))).Value!;
        var drink = (await CatalogSeed.CreateProductAsync(Service(),
            new CreateCatalogProductRequest("Drink", BasePrice: 150m))).Value!;
        return (burger, drink);
    }

    private Task<CatalogResult<CatalogProductDto>> CreateDealAsync(
        CatalogProductDto burger, CatalogProductDto drink)
        => CatalogSeed.CreateProductAsync(Service(), new CreateCatalogProductRequest(
            "Family Deal", BasePrice: 900m, IsDeal: true,
            DealComponents: new[]
            {
                new CatalogDealComponentRequest(burger.Id, 2),
                new CatalogDealComponentRequest(drink.Id, 2),
            }));

    [Fact]
    public async Task New_deal_create_convert_and_copy_require_the_entitlement()
    {
        var (burger, drink) = await ComponentsAsync();
        DenyDeals();

        var create = await CreateDealAsync(burger, drink);
        Assert.False(create.IsSuccess);
        Assert.Equal("catalog.deals_not_entitled", create.Failure!.Code);
        Assert.Equal(403, create.Failure.HttpStatus);

        // Converting a regular food into a deal is a new deal.
        var convert = await Service().UpdateProductAsync(burger.Id,
            new UpdateCatalogProductRequest("Burger", null, null, 500m, "PKR",
                IsDeal: true,
                DealComponents: new[] { new CatalogDealComponentRequest(drink.Id, 2) }));
        Assert.False(convert.IsSuccess);
        Assert.Equal("catalog.deals_not_entitled", convert.Failure!.Code);

        // With the entitlement the same create succeeds...
        GrantDeals();
        var deal = await CreateDealAsync(burger, drink);
        Assert.True(deal.IsSuccess, deal.Failure?.Message);

        // ...and copying it after a downgrade is refused (new deal).
        DenyDeals();
        var copy = await Service().CopyProductAsync(deal.Value!.Id);
        Assert.False(copy.IsSuccess);
        Assert.Equal("catalog.deals_not_entitled", copy.Failure!.Code);
    }

    [Fact]
    public async Task Existing_deal_is_grandfathered_after_downgrade()
    {
        var (burger, drink) = await ComponentsAsync();
        var deal = (await CreateDealAsync(burger, drink)).Value!;
        DenyDeals();

        // View + edit (price/name, composition unchanged shape).
        var view = await Service().GetProductAsync(deal.Id);
        Assert.True(view.IsSuccess);
        var edit = await Service().UpdateProductAsync(deal.Id,
            new UpdateCatalogProductRequest("Family Deal Large", null, null, 950m, "PKR",
                IsDeal: true,
                DealComponents: new[]
                {
                    new CatalogDealComponentRequest(burger.Id, 2),
                    new CatalogDealComponentRequest(drink.Id, 2),
                }));
        Assert.True(edit.IsSuccess, edit.Failure?.Message);

        // Deactivate + reactivate the existing deal.
        Assert.True((await Service().DeactivateProductAsync(deal.Id)).IsSuccess);
        Assert.True((await Service().ActivateProductAsync(deal.Id)).IsSuccess);

        // Delete stays open.
        Assert.True((await Service().DeleteProductAsync(deal.Id)).IsSuccess);
    }

    [Fact]
    public async Task Publish_gates_only_deals_not_already_live()
    {
        var (burger, drink) = await ComponentsAsync();
        var deal = (await CreateDealAsync(burger, drink)).Value!;
        var menu = (await Service().GetDefaultMenuAsync()).Value!;
        // The fixture create removes placements; place the deal (and a
        // component) on the menu explicitly, as the merchant would.
        var section = (await Service().CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Deals"))).Value!;
        Assert.True((await Service().AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(burger.Id, section.Id))).IsSuccess);
        Assert.True((await Service().AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(deal.Id, section.Id))).IsSuccess);

        // First publish puts a NEW deal live: refused without the
        // entitlement, and the publish-check says so up front.
        DenyDeals();
        var check = await Service().GetPublishCheckAsync(menu.Id);
        Assert.True(check.IsSuccess, check.Failure?.Message);
        Assert.Contains(check.Value!.Problems,
            p => p.Code == "catalog.deals_not_entitled");
        var refused = await Service().PublishMenuAsync(menu.Id);
        Assert.False(refused.IsSuccess);
        Assert.Equal("catalog.deals_not_entitled", refused.Failure!.Code);
        Assert.Equal(403, refused.Failure.HttpStatus);

        // Entitled publish succeeds; after a downgrade the SAME menu
        // (deal already live) republishes freely after an edit.
        GrantDeals();
        var published = await Service().PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess, published.Failure?.Message);

        DenyDeals();
        var edit = await Service().UpdateProductAsync(burger.Id,
            new UpdateCatalogProductRequest("Burger", null, null, 550m, "PKR"));
        Assert.True(edit.IsSuccess, edit.Failure?.Message);
        var republish = await Service().PublishMenuAsync(menu.Id);
        Assert.True(republish.IsSuccess, republish.Failure?.Message);
        _ = deal;
    }
}
