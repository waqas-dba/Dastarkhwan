using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Permanent product deletion (owner reversal 2026-12-16): a product
/// deletes even after it has been ordered (order history is
/// snapshot-based and FK-free — the cross-module half is
/// Dastarkhwan.Integration.Tests), the deleted food stops selling from
/// the LIVE published menu immediately without a republish (public
/// display, staff menu, order validation, trusted published read),
/// order codes of surviving foods never shift inside one published
/// version, a merely DEACTIVATED product keeps explicit-publish
/// semantics, the deal refusal names the blocking deal(s), dependent
/// cleanup is complete, and the audit row carries the product name.
/// COMPILE-VERIFIED ONLY in the authoring sandbox — first executed
/// verdict is CI.
/// </summary>
public sealed class CatalogProductDeleteTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 16, 13, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogProductDeleteTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogResolver Resolver() => new(_db, _lookup, _entitlements, _stores);

    private async Task<CatalogScenario> ScenarioAsync()
    {
        var scenario = await CatalogSeed.BuildAsync(
            _db, _tenant, _time, _actor, _stores, _lookup, _tenantStatus, publish: false);
        _entitlements.GrantBoolean(scenario.TenantId, StoreFeatureKeys.DigitalMenu);
        return scenario;
    }

    private static CatalogOrderValidationRequest Validate(
        CatalogScenario scenario, Guid menuItemId)
        => new(scenario.TenantId, scenario.StoreId, null, CatalogChannel.DineIn,
            new[] { new CatalogOrderLineRequest(menuItemId, null, Array.Empty<Guid>(), 1) });

    [Fact]
    public async Task Deleted_product_stops_selling_from_the_live_menu_immediately()
    {
        var scenario = await ScenarioAsync();
        var service = scenario.Service;
        var deleteMe = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Delete Me", BasePrice: 300m))).Value!;
        var keepMe = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Keep Me", BasePrice: 400m))).Value!;
        var deleteItem = (await CatalogSeed.AddItemAsync(service, scenario.MenuId,
            new CreateCatalogMenuItemRequest(deleteMe.Id))).Value!;
        await CatalogSeed.AddItemAsync(service, scenario.MenuId,
            new CreateCatalogMenuItemRequest(keepMe.Id));
        var published = await service.PublishMenuAsync(scenario.MenuId);
        Assert.True(published.IsSuccess, published.Failure?.Message);

        var before = await Resolver().GetPublicMenuAsync("al-noor");
        var beforeItems = before!.Sections.SelectMany(s => s.Items).ToArray();
        var deleteCode = beforeItems.Single(i => i.Name == "Delete Me").OrderCode;
        var keepCode = beforeItems.Single(i => i.Name == "Keep Me").OrderCode;
        var burgerCode = beforeItems.Single(i => i.Name == "Chicken Burger").OrderCode;
        Assert.True((await Resolver().ValidateAsync(
            Validate(scenario, deleteItem.Id))).IsValid);

        var deleted = await service.DeleteProductAsync(deleteMe.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);

        // Public display: gone at once, no republish; survivors keep
        // their exact order codes (positions never shift in a version).
        var after = await Resolver().GetPublicMenuAsync("al-noor");
        var afterItems = after!.Sections.SelectMany(s => s.Items).ToArray();
        Assert.DoesNotContain(afterItems, i => i.Name == "Delete Me");
        Assert.Equal(keepCode, afterItems.Single(i => i.Name == "Keep Me").OrderCode);
        Assert.Equal(burgerCode,
            afterItems.Single(i => i.Name == "Chicken Burger").OrderCode);

        // Staff menu: absent too — staff cannot ring up a deleted food.
        var staff = await service.GetStaffPublishedMenuAsync();
        Assert.True(staff.IsSuccess, staff.Failure?.Message);
        Assert.DoesNotContain(staff.Value!.Sections.SelectMany(s => s.Items),
            i => i.Name == "Delete Me");

        // Order validation refuses it; the survivor still validates.
        var refused = await Resolver().ValidateAsync(Validate(scenario, deleteItem.Id));
        Assert.False(refused.IsValid);
        Assert.Equal("catalog.item_unavailable", refused.FailureCode);

        // A cart minted before the deletion still resolves its code to
        // the deleted item itself (never silently to another dish);
        // validation above is what refuses it.
        var resolved = await Resolver().ResolveAsync(new CatalogPublicOrderResolutionRequest(
            scenario.TenantId, scenario.StoreId, null,
            new[] { new CatalogPublicOrderLineRequest(deleteCode, null, Array.Empty<string>(), 1) }));
        Assert.True(resolved.IsResolved, resolved.FailureCode);
        Assert.Equal(deleteItem.Id, Assert.Single(resolved.Lines).MenuItemId);

        // The trusted published read (names new order lines) omits it.
        var trusted = await Resolver().GetPublishedMenuAsync(
            scenario.TenantId, scenario.StoreId, null);
        Assert.NotNull(trusted);
        Assert.DoesNotContain(trusted!.Items, i => i.MenuItemId == deleteItem.Id);

        // The published snapshot row is history: not rewritten.
        var snapshot = await _db.PublishedMenus.IgnoreQueryFilters()
            .OrderByDescending(x => x.PublishedVersion).FirstAsync();
        Assert.Contains("Delete Me", snapshot.Content);

        // The audit row records WHAT was deleted, not only the id.
        var audit = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "catalog.product_deleted")
            .OrderByDescending(x => x.OccurredAtUtc).FirstAsync();
        Assert.Equal(deleteMe.Id.ToString("N"), audit.EntityId);
        Assert.Equal("Delete Me", audit.Reason);

        // Duplicate delete: the plain store-scoped 404.
        var again = await service.DeleteProductAsync(deleteMe.Id);
        Assert.False(again.IsSuccess);
        Assert.Equal("catalog.not_found", again.Failure!.Code);
        Assert.Equal(404, again.Failure.HttpStatus);
    }

    [Fact]
    public async Task Deactivated_product_keeps_publish_semantics_until_deleted()
    {
        var scenario = await ScenarioAsync();
        var service = scenario.Service;
        var product = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Turned Off", BasePrice: 250m))).Value!;
        var item = (await CatalogSeed.AddItemAsync(service, scenario.MenuId,
            new CreateCatalogMenuItemRequest(product.Id))).Value!;
        var published = await service.PublishMenuAsync(scenario.MenuId);
        Assert.True(published.IsSuccess, published.Failure?.Message);

        // Deactivation alone changes nothing live (explicit-publish
        // semantics, unchanged by the delete reversal): still shown,
        // still orderable, until Put live.
        var deactivated = await service.DeactivateProductAsync(product.Id);
        Assert.True(deactivated.IsSuccess, deactivated.Failure?.Message);
        var menu = await Resolver().GetPublicMenuAsync("al-noor");
        var shown = menu!.Sections.SelectMany(s => s.Items)
            .Single(i => i.Name == "Turned Off");
        Assert.True(shown.IsAvailable);
        Assert.True((await Resolver().ValidateAsync(
            Validate(scenario, item.Id))).IsValid);

        // Deletion is the immediate leg.
        var deleted = await service.DeleteProductAsync(product.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);
        var after = await Resolver().GetPublicMenuAsync("al-noor");
        Assert.DoesNotContain(after!.Sections.SelectMany(s => s.Items),
            i => i.Name == "Turned Off");
        var refused = await Resolver().ValidateAsync(Validate(scenario, item.Id));
        Assert.False(refused.IsValid);
        Assert.Equal("catalog.item_unavailable", refused.FailureCode);
    }

    [Fact]
    public async Task Delete_cleans_dependents_and_keeps_shared_groups()
    {
        var scenario = await ScenarioAsync();
        var service = scenario.Service;
        var product = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Loaded Burger", BasePrice: 600m))).Value!;
        var other = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Other Burger", BasePrice: 550m))).Value!;
        await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Large", Price: 800m));
        // Sole-use group (deleted with the food) …
        var sole = (await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Only Mine", false, 0, 2))).Value!;
        await service.CreateModifierAsync(product.Id, sole.Id,
            new CreateCatalogModifierRequest("Extra Patty", PriceDelta: 150m));
        // … and a shared reusable group (survives for the other food).
        var shared = (await service.CreateStoreModifierGroupAsync(
            new CreateCatalogModifierGroupRequest("Shared Extras", false, 0, 2))).Value!;
        var sharedSet = await service.SetModifierGroupProductsAsync(shared.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { product.Id, other.Id }));
        Assert.True(sharedSet.IsSuccess, sharedSet.Failure?.Message);
        var item = (await CatalogSeed.AddItemAsync(service, scenario.MenuId,
            new CreateCatalogMenuItemRequest(product.Id))).Value!;
        // Availability-only: a branch PRICE is refused for a sized item
        // by design (each size keeps its own price at every branch).
        var branchOverride = await service.SetBranchOverrideAsync(
            item.MenuId, item.Id, scenario.BranchB,
            new SetCatalogBranchOverrideRequest(null, IsAvailable: false));
        Assert.True(branchOverride.IsSuccess, branchOverride.Failure?.Message);

        // A staged import row matched to the food must not dangle.
        var session = new CatalogImportSession
        {
            Id = Guid.NewGuid(), TenantId = scenario.TenantId,
            StoreId = scenario.StoreId, FileName = "menu.xlsx",
            CreatedAtUtc = _time.GetUtcNow().UtcDateTime
        };
        var importRow = new CatalogImportRow
        {
            Id = Guid.NewGuid(), SessionId = session.Id, SheetName = "Sheet1",
            RowNumber = 2, ProductName = "Loaded Burger",
            MatchedProductId = product.Id
        };
        _db.ImportSessions.Add(session);
        _db.ImportRows.Add(importRow);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var deleted = await service.DeleteProductAsync(product.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);

        _db.ChangeTracker.Clear();
        Assert.False(await _db.Products.IgnoreQueryFilters()
            .AnyAsync(x => x.Id == product.Id));
        Assert.False(await _db.MenuItems.IgnoreQueryFilters()
            .AnyAsync(x => x.ProductId == product.Id));
        Assert.False(await _db.BranchItemOverrides.IgnoreQueryFilters()
            .AnyAsync(x => x.MenuItemId == item.Id));
        Assert.False(await _db.ProductVariants.IgnoreQueryFilters()
            .AnyAsync(x => x.ProductId == product.Id));
        Assert.False(await _db.ModifierGroups.IgnoreQueryFilters()
            .AnyAsync(x => x.Id == sole.Id));
        Assert.False(await _db.Modifiers.IgnoreQueryFilters()
            .AnyAsync(x => x.GroupId == sole.Id));
        Assert.False(await _db.ProductModifierGroups.IgnoreQueryFilters()
            .AnyAsync(x => x.ProductId == product.Id));
        // Shared group and the other food are untouched.
        Assert.True(await _db.ModifierGroups.IgnoreQueryFilters()
            .AnyAsync(x => x.Id == shared.Id));
        Assert.True(await _db.ProductModifierGroups.IgnoreQueryFilters()
            .AnyAsync(x => x.ProductId == other.Id && x.GroupId == shared.Id));
        Assert.True((await service.GetProductAsync(other.Id)).IsSuccess);
        var rowAfter = await _db.ImportRows.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == importRow.Id);
        Assert.Null(rowAfter.MatchedProductId);
    }

    [Fact]
    public async Task Product_inside_deals_refuses_and_names_every_blocking_deal()
    {
        var scenario = await ScenarioAsync();
        var service = scenario.Service;
        var burger = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Deal Burger", BasePrice: 500m))).Value!;
        var drink = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Deal Drink", BasePrice: 150m))).Value!;
        CatalogDealComponentRequest[] Components() => new[]
        {
            new CatalogDealComponentRequest(burger.Id, 1),
            new CatalogDealComponentRequest(drink.Id, 1)
        };
        var dealOne = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Family Deal", BasePrice: 900m, IsDeal: true,
            DealComponents: Components()))).Value!;
        var dealTwo = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Student Deal", BasePrice: 700m, IsDeal: true,
            DealComponents: Components()))).Value!;

        var refused = await service.DeleteProductAsync(burger.Id);
        Assert.False(refused.IsSuccess);
        Assert.Equal("catalog.product_in_deal", refused.Failure!.Code);
        Assert.Equal(409, refused.Failure.HttpStatus);
        Assert.Contains("Family Deal", refused.Failure.Message);
        Assert.Contains("Student Deal", refused.Failure.Message);
        Assert.Contains(dealOne.Id, refused.Failure.OffendingIds!);
        Assert.Contains(dealTwo.Id, refused.Failure.OffendingIds!);
        Assert.True((await service.GetProductAsync(burger.Id)).IsSuccess);

        // Deleting the deals themselves cascades their composition;
        // then the component deletes cleanly.
        Assert.True((await service.DeleteProductAsync(dealOne.Id)).IsSuccess);
        Assert.True((await service.DeleteProductAsync(dealTwo.Id)).IsSuccess);
        Assert.False(await _db.DealComponents.IgnoreQueryFilters().AnyAsync());
        Assert.True((await service.DeleteProductAsync(burger.Id)).IsSuccess);
    }

    [Fact]
    public async Task Cross_tenant_and_unauthorized_deletes_are_refused()
    {
        var scenario = await ScenarioAsync();
        var service = scenario.Service;
        var product = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Mine Only", BasePrice: 100m))).Value!;

        // No catalog.manage (fresh check): forbidden, product untouched.
        var unauthorized = new CatalogService(_db, _tenant,
            new TestHttpContextAccessor(_actor), _time, _stores,
            new FakeCatalogPermissionChecker(allowAll: false), _tenantStatus,
            branches: _stores, entitlements: new FakeEntitlementReader());
        var denied = await unauthorized.DeleteProductAsync(product.Id);
        Assert.False(denied.IsSuccess);
        Assert.Equal("catalog.forbidden", denied.Failure!.Code);
        Assert.Equal(403, denied.Failure.HttpStatus);

        // Another tenant: indistinguishable from missing.
        var otherTenantId = Guid.NewGuid();
        _stores.AddStore(otherTenantId);
        _tenant.Id = otherTenantId;
        var intruder = CatalogSeed.Service(
            _db, _tenant, _time, _actor, _stores, _tenantStatus);
        var foreign = await intruder.DeleteProductAsync(product.Id);
        Assert.False(foreign.IsSuccess);
        Assert.Equal("catalog.not_found", foreign.Failure!.Code);
        Assert.Equal(404, foreign.Failure.HttpStatus);

        _tenant.Id = scenario.TenantId;
        Assert.True((await service.GetProductAsync(product.Id)).IsSuccess);
    }
}
