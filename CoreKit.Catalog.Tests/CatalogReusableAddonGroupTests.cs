using System.Text;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Catalog.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Reusable add-on groups + branch choice prices + category delete/copy +
/// publish-check (Complete Menu Builder, 2026-12-16): one store-level group
/// assigned to many foods, shared edits bumping every affected menu once,
/// per-product delete = unassign only, store-level delete = delete for all,
/// branch choice price frozen at publish and charged by the validator.
/// COMPILE-VERIFIED ONLY in the authoring sandbox — first executed verdict
/// is CI (the standing project caveat).
/// </summary>
public sealed class CatalogReusableAddonGroupTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogReusableAddonGroupTests()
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

    private (Guid TenantId, Guid StoreId) SetupTenant()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        return (tenantId, store.StoreId);
    }

    private async Task<CatalogProductDto> ProductAsync(
        CatalogService service, string name, decimal? price = 500m)
    {
        var result = await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest(name, BasePrice: price));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        return result.Value!;
    }

    /// <summary>Seeds a pre-reusable-groups row directly: origin food set,
    /// assignment row only when <paramref name="assign"/> — the legacy
    /// shapes the service must keep reading (review priorities 2/4/5).</summary>
    private async Task<Guid> SeedLegacyGroupAsync(
        Guid tenantId, Guid storeId, Guid productId, string name, bool assign = false)
    {
        var group = new CatalogModifierGroup
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = storeId,
            ProductId = productId, Name = name, IsRequired = false,
            MinSelections = 0, MaxSelections = 2, DisplayOrder = 0, IsActive = true,
            CreatedAtUtc = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc)
        };
        _db.ModifierGroups.Add(group);
        _db.Modifiers.Add(new CatalogModifier
        {
            Id = Guid.NewGuid(), GroupId = group.Id, Name = "Extra Cheese",
            PriceDelta = 80m, DisplayOrder = 0, IsActive = true,
            CreatedAtUtc = group.CreatedAtUtc
        });
        if (assign)
            _db.ProductModifierGroups.Add(new CatalogProductModifierGroup
            {
                Id = Guid.NewGuid(), ProductId = productId, GroupId = group.Id,
                DisplayOrder = 0, CreatedAtUtc = group.CreatedAtUtc
            });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return group.Id;
    }

    private async Task<CatalogModifierGroupDto> StoreGroupAsync(CatalogService service)
    {
        var result = await service.CreateStoreModifierGroupAsync(
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 2,
                Choices: new[]
                {
                    new CreateCatalogModifierRequest("Extra Cheese", 80m),
                    new CreateCatalogModifierRequest("Fries", 50m, 1)
                }));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        return result.Value!;
    }

    [Fact]
    public async Task Store_group_assigns_to_many_foods_from_both_sides()
    {
        SetupTenant();
        var service = Service();
        var burger = await ProductAsync(service, "Burger");
        var pizza = await ProductAsync(service, "Pizza", 900m);
        var group = await StoreGroupAsync(service);
        Assert.Null(group.ProductId);
        Assert.Empty(group.AssignedProducts!);
        Assert.Equal(2, group.Modifiers.Count);

        var assigned = await service.SetModifierGroupProductsAsync(group.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { burger.Id, pizza.Id }));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Message);
        Assert.Equal(2, assigned.Value!.AssignedProducts!.Count);

        foreach (var product in new[] { burger, pizza })
        {
            var detail = await service.GetProductDetailAsync(product.Id);
            var loaded = Assert.Single(detail.Value!.ModifierGroups);
            Assert.Equal(group.Id, loaded.Id);
            Assert.Equal(2, loaded.AssignedProducts!.Count);
        }

        // Food side: replace-set with an empty list unassigns.
        var cleared = await service.SetProductModifierGroupsAsync(pizza.Id,
            new SetCatalogProductModifierGroupsRequest(Array.Empty<Guid>()));
        Assert.True(cleared.IsSuccess, cleared.Failure?.Message);
        Assert.Empty(cleared.Value!);
        var burgerDetail = await service.GetProductDetailAsync(burger.Id);
        Assert.Single(burgerDetail.Value!.ModifierGroups);

        var listed = await service.ListModifierGroupsAsync("ext", null);
        Assert.True(listed.IsSuccess);
        Assert.Single(listed.Value!);
    }

    [Fact]
    public async Task Duplicate_store_group_name_is_refused()
    {
        SetupTenant();
        var service = Service();
        await StoreGroupAsync(service);
        var duplicate = await service.CreateStoreModifierGroupAsync(
            new CreateCatalogModifierGroupRequest("extras", false, 0, 1));
        Assert.False(duplicate.IsSuccess);
        Assert.Equal(409, duplicate.Failure!.HttpStatus);
    }

    [Fact]
    public async Task Shared_edit_bumps_each_affected_menu_once()
    {
        SetupTenant();
        var service = Service();
        var burger = await ProductAsync(service, "Burger");
        var pizza = await ProductAsync(service, "Pizza", 900m);
        var group = await StoreGroupAsync(service);
        await service.SetModifierGroupProductsAsync(group.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { burger.Id, pizza.Id }));
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        await CatalogSeed.AddItemAsync(service, menu.Id, new CreateCatalogMenuItemRequest(burger.Id));
        await CatalogSeed.AddItemAsync(service, menu.Id, new CreateCatalogMenuItemRequest(pizza.Id));
        var before = await _db.Menus.AsNoTracking()
            .Where(x => x.Id == menu.Id).Select(x => x.Version).SingleAsync();

        var cheese = group.Modifiers.Single(m => m.Name == "Extra Cheese");
        var updated = await service.UpdateGroupModifierAsync(group.Id, cheese.Id,
            new UpdateCatalogModifierRequest("Extra Cheese", 90m, 0));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);

        var after = await _db.Menus.AsNoTracking()
            .Where(x => x.Id == menu.Id).Select(x => x.Version).SingleAsync();
        Assert.Equal(before + 1, after);
        var detail = await service.GetProductDetailAsync(pizza.Id);
        Assert.Equal(90m, Assert.Single(detail.Value!.ModifierGroups)
            .Modifiers.Single(m => m.Name == "Extra Cheese").PriceDelta);
    }

    [Fact]
    public async Task Per_product_delete_unassigns_store_delete_deletes_for_all()
    {
        SetupTenant();
        var service = Service();
        var burger = await ProductAsync(service, "Burger");
        var pizza = await ProductAsync(service, "Pizza", 900m);
        var group = await StoreGroupAsync(service);
        await service.SetModifierGroupProductsAsync(group.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { burger.Id, pizza.Id }));

        var unassigned = await service.DeleteModifierGroupAsync(burger.Id, group.Id);
        Assert.True(unassigned.IsSuccess, unassigned.Failure?.Message);
        Assert.Empty((await service.GetProductDetailAsync(burger.Id)).Value!.ModifierGroups);
        Assert.Single((await service.GetProductDetailAsync(pizza.Id)).Value!.ModifierGroups);
        Assert.Single((await service.ListModifierGroupsAsync(null, null)).Value!);

        var deleted = await service.DeleteStoreModifierGroupAsync(group.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);
        Assert.Empty((await service.GetProductDetailAsync(pizza.Id)).Value!.ModifierGroups);
        Assert.Empty((await service.ListModifierGroupsAsync(null, null)).Value!);
    }

    [Fact]
    public async Task Group_copy_is_unassigned_with_copied_choices()
    {
        SetupTenant();
        var service = Service();
        var burger = await ProductAsync(service, "Burger");
        var group = await StoreGroupAsync(service);
        await service.SetModifierGroupProductsAsync(group.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { burger.Id }));

        var copy = await service.CopyModifierGroupAsync(group.Id);
        Assert.True(copy.IsSuccess, copy.Failure?.Message);
        Assert.Equal("Extras (Copy)", copy.Value!.Name);
        Assert.Empty(copy.Value.AssignedProducts!);
        Assert.Equal(2, copy.Value.Modifiers.Count);
        Assert.All(copy.Value.Modifiers,
            m => Assert.DoesNotContain(group.Modifiers, o => o.Id == m.Id));
    }

    [Fact]
    public async Task Branch_choice_price_publishes_and_charges_branch_delta()
    {
        var (tenantId, storeId) = SetupTenant();
        var service = Service();
        var branch = _stores.AddBranch(tenantId, storeId);
        var burger = await ProductAsync(service, "Burger");
        var group = await StoreGroupAsync(service);
        await service.SetModifierGroupProductsAsync(group.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { burger.Id }));
        var cheese = group.Modifiers.Single(m => m.Name == "Extra Cheese");

        var set = await service.SetBranchModifierPriceAsync(branch.BranchId, cheese.Id,
            new SetCatalogBranchModifierPriceRequest(120m));
        Assert.True(set.IsSuccess, set.Failure?.Message);
        Assert.Equal(120m, set.Value!.PriceDelta);
        var listed = await service.ListBranchModifierOverridesAsync(branch.BranchId);
        Assert.Single(listed.Value!);

        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var item = (await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(burger.Id))).Value!;
        var published = await service.PublishMenuAsync(menu.Id);
        Assert.True(published.IsSuccess, published.Failure?.Message);

        var atBranch = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            tenantId, storeId, branch.BranchId, CatalogChannel.DineIn,
            new[] { new CatalogOrderLineRequest(item.Id, null, new[] { cheese.Id }, 1) }));
        Assert.True(atBranch.IsValid, atBranch.FailureCode);
        Assert.Equal(620m, atBranch.Total);
        Assert.Equal(120m, Assert.Single(atBranch.Lines[0].Modifiers!).PriceDelta);

        var storeWide = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            tenantId, storeId, null, CatalogChannel.DineIn,
            new[] { new CatalogOrderLineRequest(item.Id, null, new[] { cheese.Id }, 1) }));
        Assert.True(storeWide.IsValid, storeWide.FailureCode);
        Assert.Equal(580m, storeWide.Total);

        // Clearing returns the choice to the store price after republish.
        var cleared = await service.ClearBranchModifierPriceAsync(
            branch.BranchId, cheese.Id, set.Value.ConcurrencyStamp);
        Assert.True(cleared.IsSuccess, cleared.Failure?.Message);
        Assert.True(cleared.Value);
        var clearedAgain = await service.ClearBranchModifierPriceAsync(
            branch.BranchId, cheese.Id, null);
        Assert.True(clearedAgain.IsSuccess);
        Assert.False(clearedAgain.Value);
        Assert.True((await service.PublishMenuAsync(menu.Id)).IsSuccess);
        var afterClear = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            tenantId, storeId, branch.BranchId, CatalogChannel.DineIn,
            new[] { new CatalogOrderLineRequest(item.Id, null, new[] { cheese.Id }, 1) }));
        Assert.Equal(580m, afterClear.Total);
    }

    [Fact]
    public async Task Section_delete_unsections_and_copy_duplicates_placements()
    {
        var (tenantId, storeId) = SetupTenant();
        var service = Service();
        var branch = _stores.AddBranch(tenantId, storeId);
        var burger = await ProductAsync(service, "Burger");
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var section = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Burgers"))).Value!;
        var item = (await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(burger.Id, section.Id, Price: 550m))).Value!;
        await service.SetBranchOverrideAsync(menu.Id, item.Id, branch.BranchId,
            new SetCatalogBranchOverrideRequest(525m));
        await service.DeactivateSectionAsync(menu.Id, section.Id);

        var copy = await service.CopySectionAsync(menu.Id, section.Id);
        Assert.True(copy.IsSuccess, copy.Failure?.Message);
        Assert.Equal("Burgers (Copy)", copy.Value!.Name);
        Assert.False(copy.Value.IsActive);
        var detail = (await service.GetMenuAsync(menu.Id)).Value!;
        var copiedItem = Assert.Single(detail.Items, i => i.SectionId == copy.Value.Id);
        Assert.Equal(550m, copiedItem.Price);
        var menuOverrides = await service.ListMenuBranchOverridesAsync(menu.Id);
        Assert.True(menuOverrides.IsSuccess);
        Assert.Equal(2, menuOverrides.Value!.Count);

        var deleted = await service.DeleteSectionAsync(menu.Id, section.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);
        detail = (await service.GetMenuAsync(menu.Id)).Value!;
        Assert.DoesNotContain(detail.Sections, s => s.Id == section.Id);
        Assert.Contains(detail.Items, i => i.Id == item.Id && i.SectionId == null);

        // Unsectioning the copy would duplicate the unsectioned placement.
        var refused = await service.DeleteSectionAsync(menu.Id, copy.Value.Id);
        Assert.False(refused.IsSuccess);
        Assert.Equal("catalog.duplicate_item", refused.Failure!.Code);
    }

    [Fact]
    public async Task Publish_check_links_problems_to_records_without_state_change()
    {
        SetupTenant();
        var service = Service();
        var unpriced = await ProductAsync(service, "Mystery", price: null);
        var group = (await service.CreateStoreModifierGroupAsync(
            new CreateCatalogModifierGroupRequest("Empty Group", false, 0, 1))).Value!;
        await service.SetModifierGroupProductsAsync(group.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { unpriced.Id }));
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var item = (await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(unpriced.Id))).Value!;
        var versionBefore = await _db.Menus.AsNoTracking()
            .Where(x => x.Id == menu.Id).Select(x => x.Version).SingleAsync();

        var check = await service.GetPublishCheckAsync(menu.Id);
        Assert.True(check.IsSuccess, check.Failure?.Message);
        Assert.Equal(1, check.Value!.ItemCount);
        Assert.Equal(0, check.Value.DealCount);
        Assert.False(check.Value.IsPublished);
        Assert.Contains(check.Value.Problems, p =>
            p.ProductId == unpriced.Id && p.MenuItemId == item.Id);
        Assert.Contains(check.Value.Problems, p => p.GroupId == group.Id);

        var versionAfter = await _db.Menus.AsNoTracking()
            .Where(x => x.Id == menu.Id).Select(x => x.Version).SingleAsync();
        Assert.Equal(versionBefore, versionAfter);
    }

    [Fact]
    public async Task Product_copy_shares_group_and_delete_keeps_shared_group()
    {
        SetupTenant();
        var service = Service();
        var burger = await ProductAsync(service, "Burger");
        var group = await StoreGroupAsync(service);
        await service.SetModifierGroupProductsAsync(group.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { burger.Id }));
        // F-01: the source sits in a menu group first, as a merchant's
        // food does (the add-on group above is a different "group").
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(burger.Id));

        var copy = await service.CopyProductAsync(burger.Id);
        Assert.True(copy.IsSuccess, copy.Failure?.Message);
        var copiedGroup = Assert.Single(copy.Value!.ModifierGroups);
        Assert.Equal(group.Id, copiedGroup.Id);
        Assert.Equal(2, copiedGroup.AssignedProducts!.Count);

        // Deleting the source keeps the shared group for the copy.
        var deleted = await service.DeleteProductAsync(burger.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);
        Assert.Single((await service.ListModifierGroupsAsync(null, null)).Value!);
        Assert.Single((await service.GetProductDetailAsync(copy.Value.Product.Id))
            .Value!.ModifierGroups);

        // Deleting the last user removes the sole-use group with it.
        var deletedCopy = await service.DeleteProductAsync(copy.Value.Product.Id);
        Assert.True(deletedCopy.IsSuccess, deletedCopy.Failure?.Message);
        Assert.Empty((await service.ListModifierGroupsAsync(null, null)).Value!);
    }

    [Fact]
    public async Task Other_tenant_cannot_see_or_touch_groups()
    {
        SetupTenant();
        var service = Service();
        var burger = await ProductAsync(service, "Burger");
        var group = await StoreGroupAsync(service);

        var (otherTenant, otherStore) = SetupTenant();
        var otherBranch = _stores.AddBranch(otherTenant, otherStore);
        var intruder = Service();
        Assert.Empty((await intruder.ListModifierGroupsAsync(null, null)).Value!);
        var update = await intruder.UpdateStoreModifierGroupAsync(group.Id,
            new UpdateCatalogModifierGroupRequest("Hijacked", false, 0, 1, 0));
        Assert.False(update.IsSuccess);
        Assert.Equal("catalog.not_found", update.Failure!.Code);
        var assign = await intruder.SetModifierGroupProductsAsync(group.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { burger.Id }));
        Assert.False(assign.IsSuccess);
        var cheese = group.Modifiers[0];
        var branchPrice = await intruder.SetBranchModifierPriceAsync(
            otherBranch.BranchId, cheese.Id, new SetCatalogBranchModifierPriceRequest(10m));
        Assert.False(branchPrice.IsSuccess);
        Assert.Equal("catalog.not_found", branchPrice.Failure!.Code);
    }

    [Fact]
    public async Task Product_list_filters_deals()
    {
        SetupTenant();
        var service = Service();
        var burger = await ProductAsync(service, "Burger");
        var drink = await ProductAsync(service, "Drink", 150m);
        var deal = await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Family Deal", BasePrice: 900m, IsDeal: true,
            DealComponents: new[]
            {
                new CatalogDealComponentRequest(burger.Id, 1),
                new CatalogDealComponentRequest(drink.Id, 1)
            }));
        Assert.True(deal.IsSuccess, deal.Failure?.Message);

        var deals = await service.ListProductsAsync(1, 20, null, isDeal: true);
        Assert.Equal("Family Deal", Assert.Single(deals.Value!.Items).Name);
        var standard = await service.ListProductsAsync(1, 20, null, isDeal: false);
        Assert.Equal(2, standard.Value!.Items.Count);
    }

    // -- Fix cycle 1 (independent review 06): priorities 1/2/4/5. ----------

    [Fact]
    public async Task Store_level_modifier_update_toggle_and_delete()
    {
        // Priority 1 / C-1: the store-level choice operations resolve the
        // modifier through ModifierRowAsync — update, deactivate,
        // activate and delete must all run, not just compile.
        SetupTenant();
        var service = Service();
        var group = await StoreGroupAsync(service);
        var cheese = group.Modifiers.Single(m => m.Name == "Extra Cheese");
        var fries = group.Modifiers.Single(m => m.Name == "Fries");

        var updated = await service.UpdateGroupModifierAsync(group.Id, cheese.Id,
            new UpdateCatalogModifierRequest("Extra Cheese XL", 95m, 0));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        Assert.Equal("Extra Cheese XL", updated.Value!.Name);
        Assert.Equal(95m, updated.Value.PriceDelta);

        var deactivated = await service.DeactivateGroupModifierAsync(group.Id, fries.Id);
        Assert.True(deactivated.IsSuccess, deactivated.Failure?.Message);
        Assert.False(deactivated.Value!.IsActive);
        var activated = await service.ActivateGroupModifierAsync(group.Id, fries.Id);
        Assert.True(activated.IsSuccess, activated.Failure?.Message);
        Assert.True(activated.Value!.IsActive);

        var deleted = await service.DeleteGroupModifierAsync(group.Id, fries.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);
        var listed = Assert.Single((await service.ListModifierGroupsAsync(null, null)).Value!);
        var remaining = Assert.Single(listed.Modifiers);
        Assert.Equal("Extra Cheese XL", remaining.Name);
        Assert.Equal(95m, remaining.PriceDelta);
    }

    [Fact]
    public async Task Per_product_create_and_rename_refuse_taken_store_name()
    {
        // Priority 2 / M-2 (+ M-1 scenario): a per-product create is a new
        // store-level group and a rename is store-wide, whichever food
        // addresses it — "Extras" on Burger blocks "extras" on Pizza.
        var (tenantId, storeId) = SetupTenant();
        var service = Service();
        var burger = await ProductAsync(service, "Burger");
        var pizza = await ProductAsync(service, "Pizza", 900m);
        var extras = await StoreGroupAsync(service);
        await service.SetModifierGroupProductsAsync(extras.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { burger.Id }));

        var createDuplicate = await service.CreateModifierGroupAsync(pizza.Id,
            new CreateCatalogModifierGroupRequest("extras", false, 0, 1));
        Assert.False(createDuplicate.IsSuccess);
        Assert.Equal("catalog.duplicate_modifier_group_name", createDuplicate.Failure!.Code);
        Assert.Equal(409, createDuplicate.Failure.HttpStatus);

        var sauces = await service.CreateModifierGroupAsync(pizza.Id,
            new CreateCatalogModifierGroupRequest("Sauces", false, 0, 2));
        Assert.True(sauces.IsSuccess, sauces.Failure?.Message);
        // Share Sauces with Burger, then rename it THROUGH Burger onto the
        // taken name: still refused (the M-1 rename shape).
        await service.SetModifierGroupProductsAsync(sauces.Value!.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { pizza.Id, burger.Id }));
        var renameDuplicate = await service.UpdateModifierGroupAsync(
            burger.Id, sauces.Value.Id,
            new UpdateCatalogModifierGroupRequest("Extras", false, 0, 2, 0));
        Assert.False(renameDuplicate.IsSuccess);
        Assert.Equal("catalog.duplicate_modifier_group_name", renameDuplicate.Failure!.Code);
        Assert.Equal(409, renameDuplicate.Failure.HttpStatus);

        // Legacy duplicates keep their name and stay editable: two seeded
        // "Legacy" groups, one edited keeping the name (rules change).
        var legacyBurger = await SeedLegacyGroupAsync(tenantId, storeId, burger.Id, "Legacy");
        await SeedLegacyGroupAsync(tenantId, storeId, pizza.Id, "Legacy");
        var keepName = await service.UpdateModifierGroupAsync(
            burger.Id, legacyBurger,
            new UpdateCatalogModifierGroupRequest("Legacy", false, 0, 3, 0));
        Assert.True(keepName.IsSuccess, keepName.Failure?.Message);
        Assert.Equal(3, keepName.Value!.MaxSelections);
    }

    [Fact]
    public async Task Deal_refuses_groups_both_sides_and_copy_drops_legacy_extras()
    {
        // Priority 4 / M-5: assignment refuses a deal from either side,
        // and copying a deal that still carries legacy groups/variants
        // produces a deal with neither — composition only.
        var (tenantId, storeId) = SetupTenant();
        var service = Service();
        var burger = await ProductAsync(service, "Burger");
        var drink = await ProductAsync(service, "Drink", 150m);
        var deal = (await CatalogSeed.CreateProductAsync(service, new CreateCatalogProductRequest(
            "Family Deal", BasePrice: 900m, IsDeal: true,
            DealComponents: new[]
            {
                new CatalogDealComponentRequest(burger.Id, 1),
                new CatalogDealComponentRequest(drink.Id, 1)
            }))).Value!;
        var group = await StoreGroupAsync(service);

        var groupSide = await service.SetModifierGroupProductsAsync(group.Id,
            new SetCatalogModifierGroupProductsRequest(new[] { deal.Id }));
        Assert.False(groupSide.IsSuccess);
        Assert.Equal("catalog.product_is_deal", groupSide.Failure!.Code);
        var foodSide = await service.SetProductModifierGroupsAsync(deal.Id,
            new SetCatalogProductModifierGroupsRequest(new[] { group.Id }));
        Assert.False(foodSide.IsSuccess);
        Assert.Equal("catalog.product_is_deal", foodSide.Failure!.Code);

        await SeedLegacyGroupAsync(tenantId, storeId, deal.Id, "Legacy Extras", assign: true);
        _db.ProductVariants.Add(new CatalogProductVariant
        {
            Id = Guid.NewGuid(), ProductId = deal.Id, Name = "Large", Price = 1000m,
            DisplayOrder = 0, IsActive = true,
            CreatedAtUtc = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc)
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        // F-01: the deal sits in a menu group first, as a merchant's does.
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(deal.Id));

        var copy = await service.CopyProductAsync(deal.Id);
        Assert.True(copy.IsSuccess, copy.Failure?.Message);
        Assert.True(copy.Value!.Product.IsDeal);
        Assert.Equal(2, copy.Value.Product.DealComponents!.Count);
        Assert.Empty(copy.Value.ModifierGroups);
        Assert.Empty(copy.Value.Variants);
    }

    [Fact]
    public async Task Legacy_origin_group_without_assignment_shows_and_unassigns()
    {
        // Priority 5: a group with an origin food and NO assignment row
        // is still the food's group in detail, list counts, the store
        // list, publish (charged by the validator) and export — and the
        // per-product delete unassigns it cleanly.
        var (tenantId, storeId) = SetupTenant();
        var service = Service();
        var burger = await ProductAsync(service, "Burger");
        var groupId = await SeedLegacyGroupAsync(
            tenantId, storeId, burger.Id, "Legacy Extras");

        var detail = await service.GetProductDetailAsync(burger.Id);
        var loaded = Assert.Single(detail.Value!.ModifierGroups);
        Assert.Equal(groupId, loaded.Id);
        Assert.Equal(burger.Id, Assert.Single(loaded.AssignedProducts!).ProductId);
        var listed = await service.ListProductsAsync(1, 20, null);
        Assert.Equal(1, Assert.Single(listed.Value!.Items).ModifierGroupCount);
        var storeGroups = await service.ListModifierGroupsAsync(null, null);
        Assert.Equal(burger.Id,
            Assert.Single(Assert.Single(storeGroups.Value!).AssignedProducts!).ProductId);

        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var item = (await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(burger.Id))).Value!;
        Assert.True((await service.PublishMenuAsync(menu.Id)).IsSuccess);
        var cheeseId = loaded.Modifiers.Single().Id;
        var validated = await Resolver().ValidateAsync(new CatalogOrderValidationRequest(
            tenantId, storeId, null, CatalogChannel.DineIn,
            new[] { new CatalogOrderLineRequest(item.Id, null, new[] { cheeseId }, 1) }));
        Assert.True(validated.IsValid, validated.FailureCode);
        Assert.Equal(580m, validated.Total);

        var exported = await service.ExportMenuCsvAsync(null);
        Assert.True(exported.IsSuccess, exported.Failure?.Message);
        Assert.Contains("Legacy Extras", Encoding.UTF8.GetString(exported.Value!.Content));

        var unassigned = await service.DeleteModifierGroupAsync(burger.Id, groupId);
        Assert.True(unassigned.IsSuccess, unassigned.Failure?.Message);
        Assert.Empty((await service.GetProductDetailAsync(burger.Id)).Value!.ModifierGroups);
        var surviving = Assert.Single(
            (await service.ListModifierGroupsAsync(null, null)).Value!);
        Assert.Empty(surviving.AssignedProducts!);
    }
}
