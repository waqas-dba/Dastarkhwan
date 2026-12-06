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
/// Menu branch assignment (CAT-10): replace-set semantics, the empty set meaning
/// ALL branches, foreign branches failing the whole replace with the generic
/// not-found, and the assignment surfacing on the menu detail read.
/// COMPILE-VERIFIED ONLY in the authoring sandbox — first executed verdict is CI.
/// </summary>
public sealed class CatalogMenuAssignmentTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogMenuAssignmentTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service()
    {
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext()
        };
        accessor.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity(new[] { new Claim("sub", _actor.ToString()) }, "test"));
        return new CatalogService(_db, _tenant, accessor, _time, _stores,
            new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus, branches: _stores);
    }

    [Fact]
    public async Task Assignment_replaces_the_set_and_an_empty_set_means_all_branches()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        var main = _stores.AddBranch(tenantId, store.StoreId, "main");
        var second = _stores.AddBranch(tenantId, store.StoreId, "second", "Second Branch", isMain: false);
        var service = Service();
        var menu = (await service.GetDefaultMenuAsync()).Value!;

        // A fresh menu is unassigned: the detail reads the empty set (all branches).
        var fresh = await service.GetMenuAsync(menu.Id);
        Assert.Empty(fresh.Value!.BranchIds);

        var assigned = await service.SetMenuBranchesAsync(menu.Id,
            new SetCatalogMenuBranchesRequest(new[] { main.BranchId, second.BranchId }));
        Assert.True(assigned.IsSuccess);
        var detail = await service.GetMenuAsync(menu.Id);
        Assert.Equal(2, detail.Value!.BranchIds.Count);
        Assert.Contains(main.BranchId, detail.Value.BranchIds);
        Assert.Contains(second.BranchId, detail.Value.BranchIds);

        // Replace narrows to one branch…
        var narrowed = await service.SetMenuBranchesAsync(menu.Id,
            new SetCatalogMenuBranchesRequest(new[] { second.BranchId }));
        Assert.True(narrowed.IsSuccess);
        detail = await service.GetMenuAsync(menu.Id);
        Assert.Equal(new[] { second.BranchId }, detail.Value!.BranchIds);

        // …and clearing returns to all branches.
        var cleared = await service.SetMenuBranchesAsync(menu.Id,
            new SetCatalogMenuBranchesRequest(Array.Empty<Guid>()));
        Assert.True(cleared.IsSuccess);
        detail = await service.GetMenuAsync(menu.Id);
        Assert.Empty(detail.Value!.BranchIds);
        Assert.Equal(0, await _db.MenuBranches.CountAsync());
    }

    [Fact]
    public async Task A_foreign_branch_fails_the_whole_replace_and_changes_nothing()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        var main = _stores.AddBranch(tenantId, store.StoreId, "main");
        var otherTenant = Guid.NewGuid();
        var otherStore = _stores.AddStore(otherTenant);
        var foreign = _stores.AddBranch(otherTenant, otherStore.StoreId, "main");
        _tenant.Id = tenantId;
        var service = Service();
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        await service.SetMenuBranchesAsync(menu.Id,
            new SetCatalogMenuBranchesRequest(new[] { main.BranchId }));

        var result = await service.SetMenuBranchesAsync(menu.Id,
            new SetCatalogMenuBranchesRequest(new[] { main.BranchId, foreign.BranchId }));
        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.not_found", result.Failure!.Code);

        // The previous assignment is untouched — never partially applied.
        var detail = await service.GetMenuAsync(menu.Id);
        Assert.Equal(new[] { main.BranchId }, detail.Value!.BranchIds);
    }

    [Fact]
    public async Task Assignment_on_an_archived_menu_is_frozen()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        var main = _stores.AddBranch(tenantId, store.StoreId, "main");
        var service = Service();
        var menu = (await service.CreateMenuAsync(new CreateCatalogMenuRequest("Seasonal"))).Value!;
        await service.ArchiveMenuAsync(menu.Id);

        var result = await service.SetMenuBranchesAsync(menu.Id,
            new SetCatalogMenuBranchesRequest(new[] { main.BranchId }));
        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.menu_archived", result.Failure!.Code);
    }
}
