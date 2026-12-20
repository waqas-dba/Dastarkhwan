using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using CoreKit.Catalog.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// OB-02: the menu summary read — explicit-tenant, read-only (never
/// lazy-creates the default menu), published/sellable facts from the live
/// snapshot (unsectioned-only does not count), draft problem codes from
/// the same composition publish-check answers.
/// </summary>
public sealed class CatalogMenuSummaryTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogMenuSummaryTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service() => new(
        _db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
        new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus,
        branches: _stores, entitlements: new FakeEntitlementReader());

    private Guid SetupStore()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        return tenantId;
    }

    [Fact]
    public async Task NoMenu_ReadsNone_AndCreatesNothing()
    {
        var tenantId = SetupStore();

        var summary = await Service().GetMenuSummaryAsync(tenantId);

        Assert.False(summary.HasMenu);
        Assert.False(summary.IsPublished);
        Assert.Equal(0, summary.SellablePublishedItemCount);
        // No-write-on-read: the summary must not lazy-create the menu.
        Assert.Equal(0, await _db.Menus.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task NoStore_ReadsNone()
    {
        var summary = await Service().GetMenuSummaryAsync(Guid.NewGuid());
        Assert.False(summary.HasMenu);
    }

    [Fact]
    public async Task DraftMenuWithSectionAndFood_Unpublished_NoDraftProblems()
    {
        var tenantId = SetupStore();
        var service = Service();
        var product = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: 450m))).Value!;
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        await CatalogSeed.AddItemAsync(service, menu.Id, new CreateCatalogMenuItemRequest(product.Id));

        var summary = await service.GetMenuSummaryAsync(tenantId);

        Assert.True(summary.HasMenu);
        Assert.Equal(menu.Id, summary.MenuId);
        Assert.False(summary.IsPublished);
        Assert.True(summary.HasActiveSection);
        Assert.Equal(0, summary.SellablePublishedItemCount);
        Assert.Empty(summary.DraftProblemCodes);
    }

    [Fact]
    public async Task EmptyDraftMenu_DraftProblemsMatchPublishCheck()
    {
        var tenantId = SetupStore();
        var service = Service();
        var menu = (await service.GetDefaultMenuAsync()).Value!;

        var summary = await service.GetMenuSummaryAsync(tenantId);
        var check = await service.GetPublishCheckAsync(menu.Id);

        Assert.True(check.IsSuccess);
        Assert.Equal(
            check.Value!.Problems.Select(p => p.Code).Distinct().OrderBy(c => c),
            summary.DraftProblemCodes.OrderBy(c => c));
        Assert.Contains("catalog.publish_no_sellable_items", summary.DraftProblemCodes);
        Assert.False(summary.HasActiveSection);
    }

    [Fact]
    public async Task PublishedMenu_SellableCountFromLiveSnapshot_ExplicitTenantWithoutClaim()
    {
        var tenantId = SetupStore();
        var service = Service();
        var product = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: 450m))).Value!;
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        await CatalogSeed.AddItemAsync(service, menu.Id, new CreateCatalogMenuItemRequest(product.Id));
        var published = await service.PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess, published.Failure?.Message);

        // Resume before switch-tenant: no ambient tenant claim at all.
        _tenant.Id = null;
        var summary = await Service().GetMenuSummaryAsync(tenantId);

        Assert.True(summary.HasMenu);
        Assert.True(summary.IsPublished);
        Assert.Equal(1, summary.PublishedVersion);
        Assert.False(summary.HasUnpublishedChanges);
        Assert.Equal(1, summary.SellablePublishedItemCount);
        Assert.Null(summary.ServingWarning);
    }

    [Fact]
    public async Task UnsectionedOnlyPublished_SellableCountZero()
    {
        var tenantId = SetupStore();
        var service = Service();
        var product = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Fries", BasePrice: 200m))).Value!;
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        // Legacy unsectioned placement seeded directly (AddMenuItem refuses
        // a missing group since 2026-12-16).
        _db.MenuItems.Add(new CoreKit.Catalog.Domain.CatalogMenuItem
        {
            Id = Guid.NewGuid(), MenuId = menu.Id, SectionId = null, ProductId = product.Id,
            CreatedAtUtc = _time.Now.UtcDateTime, CreatedBy = _actor,
        });
        await _db.SaveChangesAsync();
        var published = await service.PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess, published.Failure?.Message);

        var summary = await service.GetMenuSummaryAsync(tenantId);

        Assert.True(summary.IsPublished);
        Assert.Equal(0, summary.SellablePublishedItemCount);
        Assert.False(summary.HasActiveSection);
    }

    [Fact]
    public async Task DraftEditAfterPublish_HasUnpublishedChanges()
    {
        var tenantId = SetupStore();
        var service = Service();
        var product = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: 450m))).Value!;
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        await CatalogSeed.AddItemAsync(service, menu.Id, new CreateCatalogMenuItemRequest(product.Id));
        await service.PublishMenuAsync(menu.Id);
        var fries = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Fries", BasePrice: 200m))).Value!;
        await CatalogSeed.AddItemAsync(service, menu.Id, new CreateCatalogMenuItemRequest(fries.Id));

        var summary = await service.GetMenuSummaryAsync(tenantId);

        Assert.True(summary.IsPublished);
        Assert.True(summary.HasUnpublishedChanges);
        Assert.Equal(1, summary.SellablePublishedItemCount);
    }
}
