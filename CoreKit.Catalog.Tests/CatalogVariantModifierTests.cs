using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Variants and modifiers (D-076, CAT-07): absolute variant prices, additive
/// modifier deltas, server-side selection-rule validation, name uniqueness
/// within the parent, and the product-detail read that carries the whole
/// sellable configuration. COMPILE-VERIFIED ONLY in the authoring sandbox —
/// the first executed verdict is CI (the standing project caveat).
/// </summary>
public sealed class CatalogVariantModifierTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogVariantModifierTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service(ICatalogPermissionChecker? checker)
    {
        var accessor = new TestHttpContextAccessor(_actor);
        return new CatalogService(_db, _tenant, accessor, _time, _stores, checker, _tenantStatus, entitlements: new FakeEntitlementReader());
    }

    private static FakeCatalogPermissionChecker AllowAll => new(allowAll: true);

    private async Task<CatalogProductDto> CreateProductAsync(Guid tenantId, decimal? basePrice = 450m)
    {
        _tenant.Id = tenantId;
        _stores.AddStore(tenantId);
        var result = await CatalogSeed.CreateProductAsync(Service(AllowAll),
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: basePrice));
        Assert.True(result.IsSuccess);
        return result.Value!;
    }

    [Fact]
    public async Task Variants_carry_absolute_prices_and_unique_names_per_product()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        var service = Service(AllowAll);

        var small = await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Small", 350m));
        Assert.True(small.IsSuccess);
        Assert.Equal(350m, small.Value!.Price);
        Assert.True(small.Value.IsActive);

        var duplicate = await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Small", Price: 375m));
        Assert.False(duplicate.IsSuccess);
        Assert.Equal("catalog.duplicate_variant_name", duplicate.Failure!.Code);
        Assert.Equal(409, duplicate.Failure.HttpStatus);

        var negative = await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Broken", Price: -5m));
        Assert.False(negative.IsSuccess);
        Assert.Equal("catalog.validation", negative.Failure!.Code);

        var detail = await service.GetProductDetailAsync(product.Id);
        Assert.True(detail.IsSuccess);
        Assert.Single(detail.Value!.Variants);
        Assert.Equal("Small", detail.Value.Variants[0].Name);
    }

    [Fact]
    public async Task Variant_price_change_is_audited_distinctly_and_activation_is_idempotent()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        var service = Service(AllowAll);
        var variant = (await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Large", Price: 650m))).Value!;

        var repriced = await service.UpdateVariantAsync(product.Id, variant.Id,
            new UpdateCatalogVariantRequest("Large", 675m, 0));
        Assert.True(repriced.IsSuccess);
        Assert.Equal(675m, repriced.Value!.Price);

        var off = await service.DeactivateVariantAsync(product.Id, variant.Id);
        Assert.True(off.IsSuccess);
        Assert.False(off.Value!.IsActive);
        var offAgain = await service.DeactivateVariantAsync(product.Id, variant.Id);
        Assert.True(offAgain.IsSuccess);

        var operations = await _db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).Select(x => x.Operation).ToListAsync();
        Assert.Contains("catalog.variant_price_changed", operations);
        Assert.Contains("catalog.variant_deactivated", operations);
    }

    [Fact]
    public async Task Modifier_groups_validate_the_selection_rules_server_side()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        var service = Service(AllowAll);

        // Required with a zero minimum: the customer could skip a required choice.
        var requiredNoMin = await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Choose a drink", true, 0, 1));
        Assert.False(requiredNoMin.IsSuccess);
        Assert.Equal("catalog.validation", requiredNoMin.Failure!.Code);

        // Minimum above maximum.
        var inverted = await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Toppings", false, 3, 2));
        Assert.False(inverted.IsSuccess);

        // Zero maximum: nothing could ever be selected.
        var zeroMax = await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Toppings", false, 0, 0));
        Assert.False(zeroMax.IsSuccess);

        var valid = await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Choose a drink", true, 1, 1));
        Assert.True(valid.IsSuccess);
        Assert.True(valid.Value!.IsRequired);
        Assert.Equal(1, valid.Value.MinSelections);
    }

    [Fact]
    public async Task Modifiers_are_additive_named_uniquely_per_group_and_priced_non_negative()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        var service = Service(AllowAll);
        var group = (await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 3))).Value!;

        var cheese = await service.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("Extra Cheese", 80m));
        Assert.True(cheese.IsSuccess);
        Assert.Equal(80m, cheese.Value!.PriceDelta);

        var free = await service.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("No Onion", PriceDelta: 0m));
        Assert.True(free.IsSuccess);

        var duplicate = await service.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("Extra Cheese", PriceDelta: 90m));
        Assert.False(duplicate.IsSuccess);
        Assert.Equal("catalog.duplicate_modifier_name", duplicate.Failure!.Code);

        var negative = await service.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("Discount", PriceDelta: -10m));
        Assert.False(negative.IsSuccess);
        Assert.Equal("catalog.validation", negative.Failure!.Code);

        var detail = await service.GetProductDetailAsync(product.Id);
        Assert.True(detail.IsSuccess);
        var loaded = Assert.Single(detail.Value!.ModifierGroups);
        Assert.Equal(2, loaded.Modifiers.Count);
    }

    [Fact]
    public async Task Foreign_product_children_answer_not_found()
    {
        var tenantId = Guid.NewGuid();
        var otherTenant = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        var sibling = await CreateProductAsync(tenantId);
        var foreignProduct = await CreateProductAsync(otherTenant);
        _tenant.Id = tenantId;
        var service = Service(AllowAll);
        var group = (await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 2))).Value!;

        // A group of product A addressed under product B OF THE SAME TENANT does
        // not resolve: children are scoped strictly through their own parent.
        var crossProduct = await service.CreateModifierAsync(sibling.Id, group.Id,
            new CreateCatalogModifierRequest("Sneaky", PriceDelta: 10m));
        Assert.False(crossProduct.IsSuccess);
        Assert.Equal("catalog.not_found", crossProduct.Failure!.Code);

        // And a product of another tenant is invisible at the product check.
        var crossTenant = await service.CreateModifierAsync(foreignProduct.Id, group.Id,
            new CreateCatalogModifierRequest("Sneaky", PriceDelta: 10m));
        Assert.False(crossTenant.IsSuccess);
        Assert.Equal("catalog.not_found", crossTenant.Failure!.Code);

        var missing = await service.CreateVariantAsync(Guid.NewGuid(),
            new CreateCatalogVariantRequest("Ghost", Price: 100m));
        Assert.False(missing.IsSuccess);
        Assert.Equal("catalog.not_found", missing.Failure!.Code);
    }

    [Fact]
    public async Task Product_changes_bump_the_draft_revision_of_menus_placing_the_product()
    {
        // Decision 5 honesty: a variant added after a menu placed the product
        // changes what the next publish would produce, so the menu's draft
        // revision must move even though the menu's own rows were not edited.
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId);
        var service = Service(AllowAll);
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        await CatalogSeed.AddItemAsync(service, menu.Id, new CreateCatalogMenuItemRequest(product.Id));

        var before = (await _db.Menus.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == menu.Id)).Version;
        var created = await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Family", Price: 1500m));
        Assert.True(created.IsSuccess);
        var after = (await _db.Menus.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Id == menu.Id)).Version;
        Assert.Equal(before + 1, after);
    }
    [Fact]
    public async Task Delete_variant_group_and_modifier_removes_configuration_and_list_shows_counts()
    {
        var tenantId = Guid.NewGuid();
        var product = await CreateProductAsync(tenantId, basePrice: null);
        var service = Service(AllowAll);
        var small = (await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Small", 350m))).Value!;
        var large = (await service.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Large", 550m))).Value!;
        var group = (await service.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 2))).Value!;
        var cheese = (await service.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("Extra Cheese", 50m))).Value!;

        // Owner list summary: sizes/add-ons visible without a detail fetch.
        var listed = (await service.ListProductsAsync(1, 50, null)).Value!.Items
            .Single(x => x.Id == product.Id);
        Assert.Equal(2, listed.VariantCount);
        Assert.Equal(350m, listed.VariantFromPrice);
        Assert.Equal(1, listed.ModifierGroupCount);

        Assert.True((await service.DeleteModifierAsync(product.Id, group.Id, cheese.Id)).IsSuccess);
        Assert.True((await service.DeleteVariantAsync(product.Id, large.Id)).IsSuccess);
        Assert.True((await service.DeleteModifierGroupAsync(product.Id, group.Id)).IsSuccess);

        var detail = (await service.GetProductDetailAsync(product.Id)).Value!;
        Assert.Single(detail.Variants);
        Assert.Equal(small.Id, detail.Variants[0].Id);
        Assert.Empty(detail.ModifierGroups);
        Assert.Equal(1, detail.Product.VariantCount);
        Assert.Equal(0, detail.Product.ModifierGroupCount);

        // Deleting again / foreign ids answer not_found, never throw.
        var again = await service.DeleteVariantAsync(product.Id, large.Id);
        Assert.False(again.IsSuccess);
        Assert.Equal("catalog.not_found", again.Failure!.Code);
    }
}
