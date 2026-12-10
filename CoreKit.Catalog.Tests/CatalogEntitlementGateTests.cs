using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Catalog.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// D-146F (owner directive 2026-12-10): no plan, no menu operations. Menu
/// WRITE operations (catalog.manage) require the plan's store.digital_menu
/// entitlement, fail closed; reads stay open, and the owner's own menu CSV
/// export stays available without a plan.
/// </summary>
public sealed class CatalogEntitlementGateTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();
    private readonly FakeEntitlementReader _entitlements = new();

    public CatalogEntitlementGateTests()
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

    [Fact]
    public async Task No_plan_refuses_menu_writes_but_allows_reads_and_export()
    {
        _entitlements.Granted = false;

        var create = await Service().CreateProductAsync(
            new CreateCatalogProductRequest("Chicken Burger", null, null, null, null, 450m));
        Assert.False(create.IsSuccess);
        Assert.Equal("catalog.entitlement_not_configured", create.Failure!.Code);
        Assert.Equal(403, create.Failure.HttpStatus);

        var menu = await Service().GetDefaultMenuAsync();
        Assert.True(menu.IsSuccess);

        var publish = await Service().PublishMenuAsync(menu.Value!.Id);
        Assert.False(publish.IsSuccess);
        Assert.Equal("catalog.entitlement_not_configured", publish.Failure!.Code);

        var export = await Service().ExportMenuCsvAsync(null);
        Assert.True(export.IsSuccess);
    }

    [Fact]
    public async Task Plan_with_digital_menu_allows_menu_writes()
    {
        _entitlements.Granted = true;

        var create = await Service().CreateProductAsync(
            new CreateCatalogProductRequest("Chicken Burger", null, null, null, null, 450m));
        Assert.True(create.IsSuccess);
    }
}
