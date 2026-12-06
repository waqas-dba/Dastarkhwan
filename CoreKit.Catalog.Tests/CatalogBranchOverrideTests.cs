using System.Security.Claims;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Branch item overrides and THE price rules (D-076 decisions 3 and 4, CAT-08):
/// the branch override outranks the item price, which outranks the product base
/// price; a null override price falls through (it never means unavailable);
/// variant prices replace, modifier deltas add. Branch identity is validated
/// through Store's resolver — a foreign branch answers catalog.not_found.
/// COMPILE-VERIFIED ONLY in the authoring sandbox — first executed verdict is CI.
/// </summary>
public sealed class CatalogBranchOverrideTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogBranchOverrideTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service(ICatalogPermissionChecker? checker)
    {
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext()
        };
        accessor.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity(new[] { new Claim("sub", _actor.ToString()) }, "test"));
        return new CatalogService(_db, _tenant, accessor, _time, _stores, checker, _tenantStatus,
            branches: _stores);
    }

    private static FakeCatalogPermissionChecker AllowAll => new(allowAll: true);

    /// <summary>Sets up a tenant, its store and main branch, one product and its
    /// placement on the default menu; returns the pieces the override tests use.</summary>
    private async Task<(Guid TenantId, StoreBranchSummary Branch, CatalogMenuItemDto Item)> SetupAsync(
        decimal? productPrice = 450m, decimal? itemPrice = null)
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        var branch = _stores.AddBranch(tenantId, store.StoreId);
        var service = Service(AllowAll);
        var product = (await service.CreateProductAsync(
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: productPrice))).Value!;
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var item = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(product.Id, Price: itemPrice))).Value!;
        return (tenantId, branch, item);
    }

    [Fact]
    public async Task Set_override_upserts_and_a_price_change_is_audited_distinctly()
    {
        var (_, branch, item) = await SetupAsync();
        var service = Service(AllowAll);

        var created = await service.SetBranchOverrideAsync(item.MenuId, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(500m));
        Assert.True(created.IsSuccess);
        Assert.Equal(500m, created.Value!.Price);
        Assert.True(created.Value.IsAvailable);

        var updated = await service.SetBranchOverrideAsync(item.MenuId, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(525m, IsAvailable: false));
        Assert.True(updated.IsSuccess);
        Assert.Equal(created.Value.Id, updated.Value!.Id);
        Assert.Equal(525m, updated.Value.Price);
        Assert.False(updated.Value.IsAvailable);

        var list = await service.ListBranchOverridesAsync(item.MenuId, item.Id);
        Assert.True(list.IsSuccess);
        Assert.Single(list.Value!);

        var operations = await _db.AuditLogs.IgnoreQueryFilters()
            .Select(x => x.Operation).ToListAsync();
        Assert.Contains("catalog.branch_override_set", operations);
        Assert.Contains("catalog.branch_override_price_changed", operations);
    }

    [Fact]
    public async Task Clear_override_is_idempotent_and_restores_the_fallback()
    {
        var (_, branch, item) = await SetupAsync();
        var service = Service(AllowAll);
        await service.SetBranchOverrideAsync(item.MenuId, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(500m));

        var cleared = await service.ClearBranchOverrideAsync(item.MenuId, item.Id, branch.BranchId);
        Assert.True(cleared.IsSuccess);
        Assert.True(cleared.Value);
        var again = await service.ClearBranchOverrideAsync(item.MenuId, item.Id, branch.BranchId);
        Assert.True(again.IsSuccess);
        Assert.False(again.Value);
        var list = await service.ListBranchOverridesAsync(item.MenuId, item.Id);
        Assert.Empty(list.Value!);
    }

    [Fact]
    public async Task A_foreign_or_unknown_branch_answers_not_found()
    {
        var (tenantId, _, item) = await SetupAsync();
        var service = Service(AllowAll);

        var unknown = await service.SetBranchOverrideAsync(item.MenuId, item.Id, Guid.NewGuid(),
            new SetCatalogBranchOverrideRequest(500m));
        Assert.False(unknown.IsSuccess);
        Assert.Equal("catalog.not_found", unknown.Failure!.Code);

        // A branch that exists — but under another tenant — is equally invisible.
        var otherTenant = Guid.NewGuid();
        var otherStore = _stores.AddStore(otherTenant);
        var foreign = _stores.AddBranch(otherTenant, otherStore.StoreId);
        _tenant.Id = tenantId;
        var crossTenant = await service.SetBranchOverrideAsync(item.MenuId, item.Id, foreign.BranchId,
            new SetCatalogBranchOverrideRequest(500m));
        Assert.False(crossTenant.IsSuccess);
        Assert.Equal("catalog.not_found", crossTenant.Failure!.Code);
    }

    [Fact]
    public async Task A_negative_override_price_is_rejected()
    {
        var (_, branch, item) = await SetupAsync();
        var result = await Service(AllowAll).SetBranchOverrideAsync(item.MenuId, item.Id,
            branch.BranchId, new SetCatalogBranchOverrideRequest(-1m));
        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.validation", result.Failure!.Code);
    }

    // ------------------------------------------------------- THE price rules

    [Fact]
    public void Price_resolution_follows_branch_then_item_then_product()
    {
        Assert.Equal(500m, CatalogPricing.ResolveBasePrice(500m, 475m, 450m));
        Assert.Equal(475m, CatalogPricing.ResolveBasePrice(null, 475m, 450m));
        Assert.Equal(450m, CatalogPricing.ResolveBasePrice(null, null, 450m));
        // No price anywhere: not orderable — the resolver answers null, and the
        // order-validation contract turns that into catalog.price_missing.
        Assert.Null(CatalogPricing.ResolveBasePrice(null, null, null));
    }

    [Fact]
    public void Unit_price_variant_replaces_and_modifiers_add()
    {
        // Variant price replaces the resolved base entirely; deltas then add.
        Assert.Equal(730m, CatalogPricing.ComposeUnitPrice(450m, 650m, new[] { 80m, 0m }));
        // No variant: deltas add onto the resolved base.
        Assert.Equal(530m, CatalogPricing.ComposeUnitPrice(450m, null, new[] { 80m }));
        // A variant can price a line whose base resolution found nothing.
        Assert.Equal(650m, CatalogPricing.ComposeUnitPrice(null, 650m, Array.Empty<decimal>()));
        // Nothing priced anywhere: null — not orderable.
        Assert.Null(CatalogPricing.ComposeUnitPrice(null, null, new[] { 80m }));
    }
}
