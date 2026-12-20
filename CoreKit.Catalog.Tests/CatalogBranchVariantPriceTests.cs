using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Catalog.Tests.Support;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Branch size prices (Q-09, L4-08): one branch charges a different
/// absolute price for one size; the price freezes at publish, the order
/// validator charges it at that branch only, unset = the one store size
/// price, and clearing returns the size to the store price.
/// </summary>
public sealed class CatalogBranchVariantPriceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogBranchVariantPriceTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service() => new(_db, _tenant,
        new TestHttpContextAccessor(_actor), _time, _stores,
        new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus,
        branches: _stores, entitlements: new FakeEntitlementReader());

    private CatalogResolver Resolver() =>
        new(_db, _lookup, new FakeSubscriptionEntitlementReader(), _stores);

    [Fact]
    public async Task Branch_size_price_publishes_and_charges_branch_price_only()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        var branchA = _stores.AddBranch(tenantId, store.StoreId);
        var branchB = _stores.AddBranch(tenantId, store.StoreId);
        var service = Service();

        var pizza = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Pizza", BasePrice: 500m))).Value!;
        var large = (await service.CreateVariantAsync(pizza.Id,
            new CreateCatalogVariantRequest("Large", 900m))).Value!;
        var small = (await service.CreateVariantAsync(pizza.Id,
            new CreateCatalogVariantRequest("Small", 500m, 1))).Value!;

        // Large costs more at branch A only; Small keeps the store price.
        var set = await service.SetBranchVariantPriceAsync(branchA.BranchId, large.Id,
            new SetCatalogBranchVariantPriceRequest(1100m));
        Assert.True(set.IsSuccess, set.Failure?.Message);
        Assert.Equal(1100m, set.Value!.Price);
        Assert.Equal(pizza.Id, set.Value.ProductId);
        var listed = await service.ListBranchVariantOverridesAsync(branchA.BranchId);
        Assert.Single(listed.Value!);
        Assert.Empty((await service.ListBranchVariantOverridesAsync(branchB.BranchId)).Value!);

        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var item = (await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(pizza.Id))).Value!;
        var published = await service.PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess, published.Failure?.Message);

        async Task<decimal?> ChargeAsync(Guid? branchId, Guid variantId)
        {
            var result = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
                tenantId, store.StoreId, branchId, CatalogChannel.DineIn,
                new[] { new CatalogOrderLineRequest(item.Id, variantId, Array.Empty<Guid>(), 1) }));
            Assert.True(result.IsValid, result.FailureCode);
            return result.Total;
        }

        Assert.Equal(1100m, await ChargeAsync(branchA.BranchId, large.Id));
        Assert.Equal(900m, await ChargeAsync(branchB.BranchId, large.Id));
        Assert.Equal(900m, await ChargeAsync(null, large.Id));
        Assert.Equal(500m, await ChargeAsync(branchA.BranchId, small.Id));

        // Staff menu at branch A shows the same size price it charges.
        var staff = await service.GetStaffPublishedMenuAsync(branchA.BranchId);
        Assert.True(staff.IsSuccess, staff.Failure?.Message);
        var staffItem = staff.Value!.Sections.SelectMany(s => s.Items).Single();
        Assert.Equal(1100m, staffItem.Variants.Single(v => v.VariantId == large.Id).Price);
        Assert.Equal(500m, staffItem.DisplayPrice);

        // Clearing returns Large to the store price after republish;
        // clearing again is an idempotent no-op.
        var cleared = await service.ClearBranchVariantPriceAsync(
            branchA.BranchId, large.Id, set.Value.ConcurrencyStamp);
        Assert.True(cleared.IsSuccess, cleared.Failure?.Message);
        Assert.True(cleared.Value);
        var clearedAgain = await service.ClearBranchVariantPriceAsync(
            branchA.BranchId, large.Id, null);
        Assert.True(clearedAgain.IsSuccess);
        Assert.False(clearedAgain.Value);
        Assert.True((await service.PublishMenuAsync(menu.Id)).IsSuccess);
        Assert.Equal(900m, await ChargeAsync(branchA.BranchId, large.Id));
    }

    [Fact]
    public async Task Branch_size_price_refuses_foreign_branch_and_unknown_size()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        var service = Service();
        var pizza = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Pizza", BasePrice: 500m))).Value!;
        var large = (await service.CreateVariantAsync(pizza.Id,
            new CreateCatalogVariantRequest("Large", 900m))).Value!;

        var foreignBranch = await service.SetBranchVariantPriceAsync(
            Guid.NewGuid(), large.Id, new SetCatalogBranchVariantPriceRequest(1100m));
        Assert.False(foreignBranch.IsSuccess);
        Assert.Equal("catalog.not_found", foreignBranch.Failure!.Code);

        var branch = _stores.AddBranch(tenantId, store.StoreId);
        var unknownSize = await service.SetBranchVariantPriceAsync(
            branch.BranchId, Guid.NewGuid(), new SetCatalogBranchVariantPriceRequest(1100m));
        Assert.False(unknownSize.IsSuccess);
        Assert.Equal("catalog.not_found", unknownSize.Failure!.Code);

        var negative = await service.SetBranchVariantPriceAsync(
            branch.BranchId, large.Id, new SetCatalogBranchVariantPriceRequest(-1m));
        Assert.False(negative.IsSuccess);
        Assert.Equal("catalog.validation", negative.Failure!.Code);
    }
}
