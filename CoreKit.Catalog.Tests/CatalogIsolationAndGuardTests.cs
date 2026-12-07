using System.Security.Claims;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Isolation and guard coverage (D-076): the D-030 service-layer guard discipline
/// (fresh check on writes, missing checker fails closed), the T-3 suspended-tenant
/// rule, the no-store rule, and cross-tenant non-enumeration — a foreign product
/// or menu is indistinguishable from a missing one. Same harness as
/// CatalogServiceTests. COMPILE-VERIFIED ONLY — first executed verdict is CI.
/// </summary>
public sealed class CatalogIsolationAndGuardTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogIsolationAndGuardTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service(ICatalogPermissionChecker? checker, bool withActor = true)
    {
        var accessor = new HttpContextAccessor();
        if (withActor)
        {
            accessor.HttpContext = new DefaultHttpContext();
            accessor.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", _actor.ToString()) }, "test"));
        }
        return new CatalogService(_db, _tenant, accessor, _time, _stores, checker, _tenantStatus);
    }

    private static FakeCatalogPermissionChecker AllowAll => new(allowAll: true);

    [Fact]
    public async Task A_write_without_the_manage_permission_is_forbidden_and_uses_the_fresh_check()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        var checker = new FakeCatalogPermissionChecker(allowed: new[] { CatalogPermissionNames.View });

        var result = await Service(checker).CreateProductAsync(new CreateCatalogProductRequest("Fries"));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.forbidden", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        Assert.Contains(CatalogPermissionNames.Manage, checker.FreshChecks);
        Assert.Equal(0, await _db.Products.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task A_write_with_no_permission_checker_wired_fails_closed()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);

        var result = await Service(null).CreateProductAsync(new CreateCatalogProductRequest("Fries"));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.forbidden", result.Failure!.Code);
    }

    [Fact]
    public async Task Missing_actor_outside_system_call_fails_closed_and_explicit_system_call_succeeds()
    {
        // B-02 hardening: missing identity alone must fail closed; only an explicit
        // CatalogSystemCall.Begin() scope allows trusted server composition without an actor.
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);

        var denied = await Service(null, withActor: false).CreateProductAsync(new CreateCatalogProductRequest("Fries"));
        Assert.False(denied.IsSuccess);
        Assert.Equal("catalog.forbidden", denied.Failure!.Code);

        using (CatalogSystemCall.Begin())
        {
            var result = await Service(null, withActor: false).CreateProductAsync(new CreateCatalogProductRequest("Fries"));
            Assert.True(result.IsSuccess);
        }
    }

    [Fact]
    public async Task A_suspended_tenant_fails_closed_with_tenant_suspended()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        _tenantStatus.NonActive.Add(tenantId);

        var result = await Service(AllowAll).CreateProductAsync(new CreateCatalogProductRequest("Fries"));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.tenant_suspended", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task A_throwing_tenant_status_checker_fails_closed()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        _tenantStatus.ThrowOnCheck = true;

        var result = await Service(AllowAll).GetDefaultMenuAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.tenant_suspended", result.Failure!.Code);
    }

    [Fact]
    public async Task A_tenant_without_a_store_has_no_catalog()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;

        var result = await Service(AllowAll).CreateProductAsync(new CreateCatalogProductRequest("Fries"));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.store_not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task An_unresolved_tenant_is_a_bad_request()
    {
        _tenant.Id = null;

        var result = await Service(AllowAll).CreateProductAsync(new CreateCatalogProductRequest("Fries"));

        Assert.False(result.IsSuccess);
        Assert.Equal("tenant.required", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Another_tenants_product_and_menu_are_indistinguishable_from_missing()
    {
        var ownerId = Guid.NewGuid();
        var intruderId = Guid.NewGuid();
        _stores.AddStore(ownerId);
        _stores.AddStore(intruderId);
        _tenant.Id = ownerId;
        var ownerService = Service(AllowAll);
        var product = (await ownerService.CreateProductAsync(new CreateCatalogProductRequest("Secret Sauce", BasePrice: 100m))).Value!;
        var menu = (await ownerService.GetDefaultMenuAsync()).Value!;

        _tenant.Id = intruderId;
        var intruder = Service(AllowAll);
        var read = await intruder.GetProductAsync(product.Id);
        Assert.False(read.IsSuccess);
        Assert.Equal("catalog.not_found", read.Failure!.Code);
        var menuRead = await intruder.GetMenuAsync(menu.Id);
        Assert.False(menuRead.IsSuccess);
        Assert.Equal("catalog.not_found", menuRead.Failure!.Code);
        var write = await intruder.UpdateProductAsync(product.Id,
            new UpdateCatalogProductRequest("Hijacked", null, null, null, null, 1m, "PKR"));
        Assert.False(write.IsSuccess);
        Assert.Equal("catalog.not_found", write.Failure!.Code);

        // The intruder's own lists stay empty of the owner's data.
        var list = await intruder.ListProductsAsync(1, 20, null);
        Assert.Equal(0, list.TotalCount);
        var audit = await intruder.ListAuditAsync(1, 20);
        Assert.Equal(0, audit.TotalCount);
    }

    [Fact]
    public async Task The_tenant_query_filter_itself_returns_nothing_without_a_tenant()
    {
        // The D-030 fail-closed filter, proven at the context level: rows exist,
        // but with no resolved tenant the filtered sets answer empty — never all.
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        await Service(AllowAll).CreateProductAsync(new CreateCatalogProductRequest("Fries"));

        _tenant.Id = null;
        Assert.Equal(0, await _db.Products.CountAsync());
        Assert.Equal(0, await _db.Menus.CountAsync());
        Assert.Equal(1, await _db.Products.IgnoreQueryFilters().CountAsync());
    }
}
