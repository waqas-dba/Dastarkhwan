using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Bulk menu edits (A-08, D-132 — PRD §3): two all-or-nothing transactional
/// operations over the single-item paths. The pins that matter: full-batch
/// validation first (one foreign id fails EVERYTHING, nothing applied),
/// null price legs fail a delta batch but accept SetFixed, percent results
/// round AwayFromZero then face the D-100 money standard, items already in
/// the target state are counted no-ops (never audited), audit is exactly
/// one row per changed row, and a published snapshot is untouched until
/// re-publish. Scenarios are driven through the real service surfaces.
/// </summary>
public sealed class CatalogBulkEditTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogBulkEditTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private static FakeCatalogPermissionChecker AllowAll => new(allowAll: true);

    private CatalogService Service(ICatalogPermissionChecker? checker = null)
        => new(_db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
            checker ?? AllowAll, _tenantStatus, branches: _stores, entitlements: new FakeEntitlementReader());

    /// <summary>A tenant + store + main branch, ready for catalog work.</summary>
    private async Task<(Guid TenantId, StoreBranchSummary Branch, CatalogMenuDto Menu)> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        var branch = _stores.AddBranch(tenantId, store.StoreId);
        var menu = (await Service().GetDefaultMenuAsync()).Value!;
        return (tenantId, branch, menu);
    }

    private async Task<(CatalogProductDto Product, CatalogMenuItemDto Item)> AddItemAsync(
        Guid menuId, string name, decimal? basePrice, decimal? itemPrice,
        bool isAvailable = true, Guid? sectionId = null)
    {
        var service = Service();
        var product = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest(name, BasePrice: basePrice))).Value!;
        var item = (await CatalogSeed.AddItemAsync(service, menuId,
            new CreateCatalogMenuItemRequest(product.Id, sectionId, Price: itemPrice,
                IsAvailable: isAvailable))).Value!;
        return (product, item);
    }

    private async Task<CatalogMenuItemDto> ItemAsync(Guid menuId, Guid itemId)
    {
        var detail = (await Service().GetMenuAsync(menuId)).Value!;
        return detail.Items.Single(x => x.Id == itemId);
    }

    private async Task<List<CoreKit.Catalog.Domain.CatalogAuditLog>> BulkAuditAsync(string operation)
        => await _db.AuditLogs.IgnoreQueryFilters().Where(x => x.Operation == operation).ToListAsync();

    // -- Availability ------------------------------------------------------

    [Fact]
    public async Task Overall_availability_sets_the_leg_and_counts_items_already_in_state()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);
        var (_, b) = await AddItemAsync(menu.Id, "Fries", null, 150m);
        var (_, c) = await AddItemAsync(menu.Id, "Cola", 100m, null, isAvailable: false);

        var result = await Service().BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            menu.Id, new[] { a.Id, b.Id, c.Id }, BulkAvailabilityTarget.Overall, IsAvailable: false));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(3, result.Value!.Requested);
        Assert.Equal(2, result.Value.Changed);
        Assert.Equal(1, result.Value.AlreadyInState);
        Assert.Empty(result.Value.Changes);
        Assert.False((await ItemAsync(menu.Id, a.Id)).IsAvailable);
        Assert.False((await ItemAsync(menu.Id, b.Id)).IsAvailable);
        Assert.False((await ItemAsync(menu.Id, c.Id)).IsAvailable);
    }

    [Fact]
    public async Task A_channel_target_flips_only_that_channel_applicability_boolean()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);

        var result = await Service().BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            menu.Id, new[] { a.Id }, BulkAvailabilityTarget.DineIn, IsAvailable: false));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(1, result.Value!.Changed);
        var item = await ItemAsync(menu.Id, a.Id);
        Assert.False(item.DineIn);
        // Applicability is per-channel: every other leg is untouched,
        // including the item's own availability.
        Assert.True(item.Takeaway);
        Assert.True(item.WhatsAppOrdering);
        Assert.True(item.Delivery);
        Assert.True(item.IsAvailable);
    }

    [Fact]
    public async Task The_branch_override_target_creates_a_null_price_override()
    {
        var (_, branch, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);

        var result = await Service().BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            menu.Id, new[] { a.Id }, BulkAvailabilityTarget.BranchOverride,
            IsAvailable: false, BranchId: branch.BranchId));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(1, result.Value!.Changed);
        var overrides = (await Service().ListBranchOverridesAsync(menu.Id, a.Id)).Value!;
        var row = Assert.Single(overrides);
        Assert.Equal(branch.BranchId, row.BranchId);
        Assert.Null(row.Price);
        Assert.False(row.IsAvailable);
    }

    [Fact]
    public async Task A_foreign_branch_fails_the_batch_as_not_found_and_creates_nothing()
    {
        var (tenantId, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);
        var otherTenant = Guid.NewGuid();
        var otherStore = _stores.AddStore(otherTenant);
        var foreign = _stores.AddBranch(otherTenant, otherStore.StoreId);
        _tenant.Id = tenantId;

        var result = await Service().BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            menu.Id, new[] { a.Id }, BulkAvailabilityTarget.BranchOverride,
            IsAvailable: false, BranchId: foreign.BranchId));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
        Assert.Equal(new[] { foreign.BranchId }, result.Failure.OffendingIds);
        Assert.Empty((await Service().ListBranchOverridesAsync(menu.Id, a.Id)).Value!);
    }

    // -- Prices --------------------------------------------------------------

    [Fact]
    public async Task Fixed_delta_moves_menu_item_prices_and_reports_each_change()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);
        var (_, c) = await AddItemAsync(menu.Id, "Cola", 100m, 255.55m);

        var result = await Service().BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { a.Id, c.Id }, BulkPriceTarget.MenuItemPrice,
            BulkPriceMode.FixedDelta, 50m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(2, result.Value!.Requested);
        Assert.Equal(2, result.Value.Changed);
        Assert.Equal(0, result.Value.AlreadyInState);
        Assert.Equal(
            new[]
            {
                new BulkPriceChangeDto(a.Id, 200m, 250m),
                new BulkPriceChangeDto(c.Id, 255.55m, 305.55m)
            },
            result.Value.Changes);
        Assert.Equal(250m, (await ItemAsync(menu.Id, a.Id)).Price);
        Assert.Equal(305.55m, (await ItemAsync(menu.Id, c.Id)).Price);
    }

    [Fact]
    public async Task Percent_delta_rounds_the_computed_price_away_from_zero()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, c) = await AddItemAsync(menu.Id, "Cola", 100m, 255.55m);

        var result = await Service().BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { c.Id }, BulkPriceTarget.MenuItemPrice,
            BulkPriceMode.PercentDelta, 10m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        // 255.55 × 1.10 = 281.105 → 281.11 (AwayFromZero), then D-100-clean.
        Assert.Equal(281.11m, Assert.Single(result.Value!.Changes).NewPrice);
        Assert.Equal(281.11m, (await ItemAsync(menu.Id, c.Id)).Price);
    }

    [Fact]
    public async Task Set_fixed_creates_a_price_on_a_null_leg()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, b) = await AddItemAsync(menu.Id, "Fries", null, null);

        var result = await Service().BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { b.Id }, BulkPriceTarget.MenuItemPrice,
            BulkPriceMode.SetFixed, 175m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var change = Assert.Single(result.Value!.Changes);
        Assert.Null(change.OldPrice);
        Assert.Equal(175m, change.NewPrice);
        Assert.Equal(175m, (await ItemAsync(menu.Id, b.Id)).Price);
    }

    [Fact]
    public async Task A_delta_on_a_null_leg_fails_the_whole_batch_and_changes_nothing()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);
        var (_, b) = await AddItemAsync(menu.Id, "Fries", null, null);

        var result = await Service().BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { a.Id, b.Id }, BulkPriceTarget.MenuItemPrice,
            BulkPriceMode.FixedDelta, 10m));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.validation", result.Failure!.Code);
        Assert.Equal(new[] { b.Id }, result.Failure.OffendingIds);
        // All-or-nothing: the valid sibling is NOT repriced, and no bulk
        // audit row exists for a batch that never landed.
        Assert.Equal(200m, (await ItemAsync(menu.Id, a.Id)).Price);
        Assert.Empty(await BulkAuditAsync("catalog.bulk_price_changed"));
    }

    [Fact]
    public async Task A_negative_result_price_fails_the_whole_batch()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);
        var (_, c) = await AddItemAsync(menu.Id, "Cola", 100m, 255.55m);

        var result = await Service().BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { a.Id, c.Id }, BulkPriceTarget.MenuItemPrice,
            BulkPriceMode.FixedDelta, -250m));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.validation", result.Failure!.Code);
        Assert.Equal(200m, (await ItemAsync(menu.Id, a.Id)).Price);
        Assert.Equal(255.55m, (await ItemAsync(menu.Id, c.Id)).Price);
    }

    [Fact]
    public async Task Percent_values_outside_the_band_are_validation()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);
        var service = Service();

        var tooBig = await service.BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { a.Id }, BulkPriceTarget.MenuItemPrice,
            BulkPriceMode.PercentDelta, 1000.01m));
        Assert.Equal("catalog.validation", tooBig.Failure?.Code);
        var floor = await service.BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { a.Id }, BulkPriceTarget.MenuItemPrice,
            BulkPriceMode.PercentDelta, -100m));
        Assert.Equal("catalog.validation", floor.Failure?.Code);
        Assert.Equal(200m, (await ItemAsync(menu.Id, a.Id)).Price);
    }

    [Fact]
    public async Task Branch_override_prices_upsert_and_leave_the_item_price_alone()
    {
        var (_, branch, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);

        var result = await Service().BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { a.Id }, BulkPriceTarget.BranchOverridePrice,
            BulkPriceMode.SetFixed, 999m, BranchId: branch.BranchId));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var change = Assert.Single(result.Value!.Changes);
        Assert.Equal(a.Id, change.ItemId);
        Assert.Null(change.OldPrice);
        Assert.Equal(999m, change.NewPrice);
        var row = Assert.Single((await Service().ListBranchOverridesAsync(menu.Id, a.Id)).Value!);
        Assert.Equal(999m, row.Price);
        Assert.Equal(200m, (await ItemAsync(menu.Id, a.Id)).Price);
    }

    [Fact]
    public async Task Product_base_price_reports_distinct_products_and_bumps_other_menus()
    {
        var (_, _, menu) = await SetupAsync();
        var service = Service();
        var (product, a1) = await AddItemAsync(menu.Id, "Burger", 450m, null);
        var section = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Mains"))).Value!;
        // The SAME product placed a second time, in a section: two
        // selection handles, one distinct product.
        var second = (await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(product.Id, section.Id))).Value!;
        var menu2 = (await service.CreateMenuAsync(new CreateCatalogMenuRequest("Dinner"))).Value!;
        await CatalogSeed.AddItemAsync(service, menu2.Id, new CreateCatalogMenuItemRequest(product.Id));
        await service.PublishMenuAsync(menu2.Id);
        Assert.False((await service.GetMenuAsync(menu2.Id)).Value!.Menu.HasUnpublishedChanges);

        var result = await service.BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { a1.Id, second.Id }, BulkPriceTarget.ProductBasePrice,
            BulkPriceMode.FixedDelta, 25m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        // Two placements named, ONE distinct product affected.
        Assert.Equal(1, result.Value!.Requested);
        Assert.Equal(1, result.Value.Changed);
        var change = Assert.Single(result.Value.Changes);
        Assert.Equal(product.Id, change.ItemId);
        Assert.Equal(450m, change.OldPrice);
        Assert.Equal(475m, change.NewPrice);
        // The cross-menu effect is stated: menu2 also places the product.
        Assert.Equal(1, change.OtherMenusBumped);
        Assert.Equal(475m, (await service.GetProductAsync(product.Id)).Value!.BasePrice);
        Assert.True((await service.GetMenuAsync(menu2.Id)).Value!.Menu.HasUnpublishedChanges);
    }

    // -- Batch discipline ------------------------------------------------------

    [Fact]
    public async Task One_foreign_item_id_fails_the_whole_batch_with_nothing_applied()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);
        var foreign = Guid.NewGuid();

        var result = await Service().BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            menu.Id, new[] { a.Id, foreign }, BulkAvailabilityTarget.Overall, IsAvailable: false));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.not_found", result.Failure!.Code);
        Assert.Equal(new[] { foreign }, result.Failure.OffendingIds);
        Assert.True((await ItemAsync(menu.Id, a.Id)).IsAvailable);
    }

    [Fact]
    public async Task Over_cap_and_empty_selections_are_validation()
    {
        var (_, _, menu) = await SetupAsync();
        var service = Service();

        var overCap = await service.BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            menu.Id, Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()).ToArray(),
            BulkAvailabilityTarget.Overall, IsAvailable: false));
        Assert.Equal("catalog.validation", overCap.Failure?.Code);

        var empty = await service.BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, Array.Empty<Guid>(), BulkPriceTarget.MenuItemPrice,
            BulkPriceMode.SetFixed, 100m));
        Assert.Equal("catalog.validation", empty.Failure?.Code);
    }

    [Fact]
    public async Task Duplicate_ids_are_deduplicated_before_counting()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);

        var result = await Service().BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            menu.Id, new[] { a.Id, a.Id, a.Id }, BulkAvailabilityTarget.Overall, IsAvailable: false));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(1, result.Value!.Requested);
        Assert.Equal(1, result.Value.Changed);
    }

    [Fact]
    public async Task An_archived_menu_refuses_bulk_edits()
    {
        var (_, _, _) = await SetupAsync();
        var service = Service();
        var menu = (await service.CreateMenuAsync(new CreateCatalogMenuRequest("Old Menu"))).Value!;
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);
        await service.ArchiveMenuAsync(menu.Id);

        var result = await service.BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            menu.Id, new[] { a.Id }, BulkAvailabilityTarget.Overall, IsAvailable: false));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.menu_archived", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task A_view_only_actor_is_denied_at_the_service_layer()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);
        var viewOnly = Service(new FakeCatalogPermissionChecker(allowAll: false, CatalogPermissionNames.View));

        var availability = await viewOnly.BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            menu.Id, new[] { a.Id }, BulkAvailabilityTarget.Overall, IsAvailable: false));
        Assert.Equal("catalog.forbidden", availability.Failure?.Code);
        Assert.Equal(403, availability.Failure?.HttpStatus);
        var prices = await viewOnly.BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { a.Id }, BulkPriceTarget.MenuItemPrice, BulkPriceMode.SetFixed, 100m));
        Assert.Equal("catalog.forbidden", prices.Failure?.Code);
    }

    // -- Audit + publication discipline -----------------------------------------

    [Fact]
    public async Task Audit_writes_exactly_one_row_per_changed_row_and_none_for_no_ops()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);
        var (_, b) = await AddItemAsync(menu.Id, "Fries", null, 150m);
        var (_, c) = await AddItemAsync(menu.Id, "Cola", 100m, null, isAvailable: false);
        var service = Service();

        var availability = await service.BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            menu.Id, new[] { a.Id, b.Id, c.Id }, BulkAvailabilityTarget.Overall, IsAvailable: false));
        Assert.True(availability.IsSuccess, availability.Failure?.Code);
        var availabilityRows = await BulkAuditAsync("catalog.bulk_availability_set");
        Assert.Equal(2, availabilityRows.Count);
        Assert.All(availabilityRows, row => Assert.Equal("menu_item", row.EntityType));
        Assert.Equal(
            new[] { a.Id.ToString("N"), b.Id.ToString("N") }.OrderBy(x => x),
            availabilityRows.Select(row => row.EntityId).OrderBy(x => x));

        var prices = await service.BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { a.Id }, BulkPriceTarget.MenuItemPrice,
            BulkPriceMode.PercentDelta, 10m));
        Assert.True(prices.IsSuccess, prices.Failure?.Code);
        var priceRow = Assert.Single(await BulkAuditAsync("catalog.bulk_price_changed"));
        Assert.Equal("menu_item", priceRow.EntityType);
        Assert.Equal(a.Id.ToString("N"), priceRow.EntityId);
        Assert.Equal("bulk:percent:+10.00;old:200.00;new:220.00", priceRow.Reason);
    }

    [Fact]
    public async Task A_bulk_edit_leaves_the_published_snapshot_untouched_until_republish()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);
        var service = Service();
        await service.PublishMenuAsync(menu.Id);
        var before = await _db.PublishedMenus.AsNoTracking()
            .Where(x => x.MenuId == menu.Id).Select(x => x.Content).SingleAsync();

        var result = await service.BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { a.Id }, BulkPriceTarget.MenuItemPrice,
            BulkPriceMode.FixedDelta, 50m));
        Assert.True(result.IsSuccess, result.Failure?.Code);

        var after = await _db.PublishedMenus.AsNoTracking()
            .Where(x => x.MenuId == menu.Id).Select(x => x.Content).SingleAsync();
        Assert.Equal(before, after);
        Assert.True((await service.GetMenuAsync(menu.Id)).Value!.Menu.HasUnpublishedChanges);

        await service.PublishMenuAsync(menu.Id);
        var republished = await _db.PublishedMenus.AsNoTracking()
            .Where(x => x.MenuId == menu.Id)
            .OrderByDescending(x => x.PublishedVersion).Select(x => x.Content).FirstAsync();
        Assert.NotEqual(before, republished);
    }

    [Fact]
    public async Task A_bulk_change_bumps_the_menu_version_and_the_item_stamp()
    {
        var (_, _, menu) = await SetupAsync();
        var (_, a) = await AddItemAsync(menu.Id, "Burger", 450m, 200m);
        var menuBefore = await _db.Menus.AsNoTracking().SingleAsync(x => x.Id == menu.Id);
        var itemBefore = await _db.MenuItems.AsNoTracking().SingleAsync(x => x.Id == a.Id);

        var result = await Service().BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            menu.Id, new[] { a.Id }, BulkAvailabilityTarget.Overall, IsAvailable: false));
        Assert.True(result.IsSuccess, result.Failure?.Code);

        var menuAfter = await _db.Menus.AsNoTracking().SingleAsync(x => x.Id == menu.Id);
        var itemAfter = await _db.MenuItems.AsNoTracking().SingleAsync(x => x.Id == a.Id);
        Assert.Equal(menuBefore.Version + 1, menuAfter.Version);
        Assert.NotEqual(itemBefore.ConcurrencyStamp, itemAfter.ConcurrencyStamp);
    }
}
