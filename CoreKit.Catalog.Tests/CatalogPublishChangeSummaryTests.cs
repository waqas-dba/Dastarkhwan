using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Publish change-summary + draft age (Phase 4 D5d, 2026-12-27): the
/// publish-check diffs the composed draft against the live snapshot
/// (added/removed/changed foods and groups, plain names, customer price
/// legs), and DraftChangedAtUtc stamps when the draft first diverged —
/// kept across edits, cleared on publish, honest on unpublish/re-diverge,
/// and unknown (never invented) for legacy already-diverged menus.
/// </summary>
public sealed class CatalogPublishChangeSummaryTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogPublishChangeSummaryTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service()
        => new(_db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
            new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus,
            branches: _stores, entitlements: new FakeEntitlementReader());

    private DateTime Now => _time.Now.UtcDateTime;

    private void AdvanceHours(double hours) => _time.Now = _time.Now.AddHours(hours);

    /// <summary>A store whose default menu has a "Burgers" group holding a
    /// Chicken Burger (450) and Fries (200), unpublished.</summary>
    private async Task<(Guid TenantId, Guid StoreId, CatalogMenuDto Menu,
        CatalogMenuSectionDto Section, CatalogProductDto Burger,
        CatalogProductDto Fries, CatalogMenuItemDto BurgerItem,
        CatalogMenuItemDto FriesItem)> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        var service = Service();
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var section = (await service.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Burgers"))).Value!;
        var burger = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: 450m))).Value!;
        var fries = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Fries", BasePrice: 200m))).Value!;
        var burgerItem = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(burger.Id, section.Id))).Value!;
        var friesItem = (await service.AddMenuItemAsync(menu.Id,
            new CreateCatalogMenuItemRequest(fries.Id, section.Id))).Value!;
        return (tenantId, store.StoreId, menu, section, burger, fries, burgerItem, friesItem);
    }

    private async Task<CatalogPublishCheckDto> CheckAsync(Guid menuId)
    {
        var check = await Service().GetPublishCheckAsync(menuId);
        Assert.True(check.IsSuccess, check.Failure?.Message);
        return check.Value!;
    }

    [Fact]
    public async Task Unpublished_menu_reads_all_added_with_price_legs_and_draft_stamp()
    {
        var setup = await SetupAsync();
        var startedAt = Now;
        AdvanceHours(5);

        var check = await CheckAsync(setup.Menu.Id);

        Assert.False(check.IsPublished);
        Assert.Equal(3, check.TotalChangeCount);
        var changes = check.Changes!;
        Assert.Equal(3, changes.Count);
        Assert.All(changes, c => Assert.Equal(CatalogPublishChangeKind.Added, c.Kind));
        var section = Assert.Single(changes, c => c.IsSection);
        Assert.Equal("Burgers", section.Name);
        var burger = Assert.Single(changes, c => c.Name == "Chicken Burger");
        Assert.Equal("Burgers", burger.SectionName);
        Assert.Equal(450m, burger.NewPrice);
        Assert.False(burger.NewPriceIsFrom);
        Assert.Null(burger.OldPrice);
        var fries = Assert.Single(changes, c => c.Name == "Fries");
        Assert.Equal(200m, fries.NewPrice);
        // The draft first gained content at setup time, not at check time.
        Assert.Equal(startedAt, check.DraftChangedAtUtc);
        var detail = await Service().GetMenuAsync(setup.Menu.Id);
        Assert.Equal(startedAt, detail.Value!.Menu.DraftChangedAtUtc);
    }

    [Fact]
    public async Task Published_clean_menu_has_no_changes_and_no_draft_stamp()
    {
        var setup = await SetupAsync();
        var published = await Service().PublishMenuAsync(setup.Menu.Id);
        Assert.True(published.IsSuccess, published.Failure?.Message);
        Assert.Null(published.Value!.DraftChangedAtUtc);

        var check = await CheckAsync(setup.Menu.Id);

        Assert.True(check.IsPublished);
        Assert.False(check.HasUnpublishedChanges);
        Assert.Equal(0, check.TotalChangeCount);
        Assert.Empty(check.Changes!);
        Assert.Null(check.DraftChangedAtUtc);
    }

    [Fact]
    public async Task Price_change_reads_changed_with_old_and_new_legs_and_first_divergence_stamp()
    {
        var setup = await SetupAsync();
        await Service().PublishMenuAsync(setup.Menu.Id);

        AdvanceHours(2);
        var firstEditAt = Now;
        await Service().UpdateProductAsync(setup.Burger.Id,
            new UpdateCatalogProductRequest("Chicken Burger", null, null, 475m, "PKR"));
        AdvanceHours(3);
        await Service().UpdateProductAsync(setup.Burger.Id,
            new UpdateCatalogProductRequest("Chicken Burger", null, null, 500m, "PKR"));

        var check = await CheckAsync(setup.Menu.Id);

        Assert.True(check.HasUnpublishedChanges);
        var change = Assert.Single(check.Changes!);
        Assert.Equal(1, check.TotalChangeCount);
        Assert.Equal(CatalogPublishChangeKind.Changed, change.Kind);
        Assert.Equal("Chicken Burger", change.Name);
        Assert.Equal(450m, change.OldPrice);
        Assert.Equal(500m, change.NewPrice);
        Assert.Contains("Price changed", change.Details!);
        // Age is the FIRST divergence, not the newest edit.
        Assert.Equal(firstEditAt, check.DraftChangedAtUtc);
        var detail = await Service().GetMenuAsync(setup.Menu.Id);
        Assert.Equal(firstEditAt, detail.Value!.Menu.DraftChangedAtUtc);
    }

    [Fact]
    public async Task Added_and_removed_foods_after_publish()
    {
        var setup = await SetupAsync();
        await Service().PublishMenuAsync(setup.Menu.Id);
        var service = Service();
        var shake = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Milkshake", BasePrice: 350m))).Value!;
        await service.AddMenuItemAsync(setup.Menu.Id,
            new CreateCatalogMenuItemRequest(shake.Id, setup.Section.Id));
        await service.RemoveMenuItemAsync(setup.Menu.Id, setup.FriesItem.Id);

        var check = await CheckAsync(setup.Menu.Id);

        Assert.Equal(2, check.TotalChangeCount);
        var added = Assert.Single(check.Changes!,
            c => c.Kind == CatalogPublishChangeKind.Added);
        Assert.Equal("Milkshake", added.Name);
        Assert.Equal(350m, added.NewPrice);
        var removed = Assert.Single(check.Changes!,
            c => c.Kind == CatalogPublishChangeKind.Removed);
        Assert.Equal("Fries", removed.Name);
        Assert.Equal(200m, removed.OldPrice);
        Assert.Null(removed.NewPrice);
    }

    [Fact]
    public async Task Turned_off_food_reads_removed_and_sold_out_reads_changed()
    {
        var setup = await SetupAsync();
        await Service().PublishMenuAsync(setup.Menu.Id);
        var service = Service();
        // Sold out: still composed, flagged — a Changed entry.
        var item = setup.BurgerItem;
        await service.UpdateMenuItemAsync(setup.Menu.Id, item.Id,
            new UpdateCatalogMenuItemRequest(item.SectionId, item.Price, item.Description,
                item.DisplayOrder, false, item.DineIn, item.Takeaway,
                item.WhatsAppOrdering, item.Delivery));
        // Turned off entirely: no longer composed — customers lose it.
        await service.DeactivateProductAsync(setup.Fries.Id);

        var check = await CheckAsync(setup.Menu.Id);

        var burger = Assert.Single(check.Changes!, c => c.Name == "Chicken Burger");
        Assert.Equal(CatalogPublishChangeKind.Changed, burger.Kind);
        Assert.Contains("Marked sold out", burger.Details!);
        var fries = Assert.Single(check.Changes!, c => c.Name == "Fries");
        Assert.Equal(CatalogPublishChangeKind.Removed, fries.Kind);
    }

    [Fact]
    public async Task Section_rename_is_one_group_change_not_every_food()
    {
        var setup = await SetupAsync();
        await Service().PublishMenuAsync(setup.Menu.Id);
        await Service().UpdateSectionAsync(setup.Menu.Id, setup.Section.Id,
            new UpdateCatalogMenuSectionRequest("Grill", setup.Section.DisplayOrder));

        var check = await CheckAsync(setup.Menu.Id);

        var change = Assert.Single(check.Changes!);
        Assert.True(change.IsSection);
        Assert.Equal(CatalogPublishChangeKind.Changed, change.Kind);
        Assert.Equal("Grill", change.Name);
        Assert.Contains("Renamed from 'Burgers'", change.Details!);
    }

    [Fact]
    public async Task Moving_a_food_to_a_new_group_names_both()
    {
        var setup = await SetupAsync();
        await Service().PublishMenuAsync(setup.Menu.Id);
        var service = Service();
        var sides = (await service.CreateSectionAsync(setup.Menu.Id,
            new CreateCatalogMenuSectionRequest("Sides"))).Value!;
        var item = setup.FriesItem;
        await service.UpdateMenuItemAsync(setup.Menu.Id, item.Id,
            new UpdateCatalogMenuItemRequest(sides.Id, item.Price, item.Description,
                item.DisplayOrder, item.IsAvailable, item.DineIn, item.Takeaway,
                item.WhatsAppOrdering, item.Delivery));

        var check = await CheckAsync(setup.Menu.Id);

        var section = Assert.Single(check.Changes!, c => c.IsSection);
        Assert.Equal(CatalogPublishChangeKind.Added, section.Kind);
        Assert.Equal("Sides", section.Name);
        var fries = Assert.Single(check.Changes!, c => c.Name == "Fries");
        Assert.Equal(CatalogPublishChangeKind.Changed, fries.Kind);
        Assert.Equal("Sides", fries.SectionName);
        Assert.Contains("Moved from 'Burgers' to 'Sides'", fries.Details!);
    }

    [Fact]
    public async Task Must_pick_extra_choices_change_the_from_price_leg()
    {
        var setup = await SetupAsync();
        await Service().PublishMenuAsync(setup.Menu.Id);
        await Service().CreateModifierGroupAsync(setup.Burger.Id,
            new CreateCatalogModifierGroupRequest("Choose a drink", true, 1, 1,
                Choices: new[] { new CreateCatalogModifierRequest("Cola", PriceDelta: 60m) }));

        var check = await CheckAsync(setup.Menu.Id);

        var change = Assert.Single(check.Changes!);
        Assert.Equal("Chicken Burger", change.Name);
        Assert.Equal(450m, change.OldPrice);
        Assert.False(change.OldPriceIsFrom);
        // 450 + cheapest must-pick drink: the public from-price.
        Assert.Equal(510m, change.NewPrice);
        Assert.True(change.NewPriceIsFrom);
        Assert.Contains("Extra choices 'Choose a drink' added", change.Details!);
    }

    [Fact]
    public async Task Sized_food_from_price_and_dead_base_leg()
    {
        var setup = await SetupAsync();
        var service = Service();
        var regular = (await service.CreateVariantAsync(setup.Burger.Id,
            new CreateCatalogVariantRequest("Regular", Price: 300m))).Value!;
        await service.CreateVariantAsync(setup.Burger.Id,
            new CreateCatalogVariantRequest("Large", Price: 450m));
        await service.PublishMenuAsync(setup.Menu.Id);

        // Editing the dead base leg of a sized food changes nothing a
        // customer sees: no change entry, though the draft revision moved.
        await service.UpdateProductAsync(setup.Burger.Id,
            new UpdateCatalogProductRequest("Chicken Burger", null, null, 999m, "PKR"));
        var deadLeg = await CheckAsync(setup.Menu.Id);
        Assert.True(deadLeg.HasUnpublishedChanges);
        Assert.Equal(0, deadLeg.TotalChangeCount);

        await service.UpdateVariantAsync(setup.Burger.Id, regular.Id,
            new UpdateCatalogVariantRequest("Regular", 320m, regular.DisplayOrder));
        var check = await CheckAsync(setup.Menu.Id);
        var change = Assert.Single(check.Changes!);
        Assert.Equal(300m, change.OldPrice);
        Assert.True(change.OldPriceIsFrom);
        Assert.Equal(320m, change.NewPrice);
        Assert.True(change.NewPriceIsFrom);
        Assert.Contains(change.Details!,
            d => d.Contains("Size 'Regular' price changed"));
    }

    [Fact]
    public async Task Draft_stamp_lifecycle_publish_unpublish_rediverge()
    {
        var setup = await SetupAsync();
        var service = Service();
        await service.PublishMenuAsync(setup.Menu.Id);

        // Edit, then take offline: the earlier divergence stamp stands.
        AdvanceHours(1);
        var editAt = Now;
        await service.UpdateProductAsync(setup.Burger.Id,
            new UpdateCatalogProductRequest("Chicken Burger", null, null, 475m, "PKR"));
        AdvanceHours(1);
        var unpublished = await service.UnpublishMenuAsync(setup.Menu.Id);
        Assert.Equal(editAt, unpublished.Value!.DraftChangedAtUtc);
        var offlineCheck = await CheckAsync(setup.Menu.Id);
        Assert.False(offlineCheck.IsPublished);
        Assert.All(offlineCheck.Changes!,
            c => Assert.Equal(CatalogPublishChangeKind.Added, c.Kind));
        Assert.Equal(editAt, offlineCheck.DraftChangedAtUtc);

        // Publish clears; taking a clean menu offline stamps that moment;
        // a later edit keeps it; republishing clears again.
        AdvanceHours(1);
        var republished = await service.PublishMenuAsync(setup.Menu.Id);
        Assert.Null(republished.Value!.DraftChangedAtUtc);
        AdvanceHours(1);
        var offlineAt = Now;
        var offline = await service.UnpublishMenuAsync(setup.Menu.Id);
        Assert.Equal(offlineAt, offline.Value!.DraftChangedAtUtc);
        AdvanceHours(1);
        await service.UpdateProductAsync(setup.Burger.Id,
            new UpdateCatalogProductRequest("Chicken Burger", null, null, 500m, "PKR"));
        var detail = await service.GetMenuAsync(setup.Menu.Id);
        Assert.Equal(offlineAt, detail.Value!.Menu.DraftChangedAtUtc);
        await service.PublishMenuAsync(setup.Menu.Id);

        // Re-diverge after publish: a fresh true stamp.
        AdvanceHours(1);
        var redivergeAt = Now;
        await service.UpdateProductAsync(setup.Burger.Id,
            new UpdateCatalogProductRequest("Chicken Burger", null, null, 525m, "PKR"));
        var check = await CheckAsync(setup.Menu.Id);
        Assert.Equal(redivergeAt, check.DraftChangedAtUtc);
    }

    [Fact]
    public async Task Legacy_unknown_age_reads_null_and_is_never_restamped_younger()
    {
        var setup = await SetupAsync();
        var service = Service();
        await service.PublishMenuAsync(setup.Menu.Id);
        AdvanceHours(1);
        await service.UpdateProductAsync(setup.Burger.Id,
            new UpdateCatalogProductRequest("Chicken Burger", null, null, 475m, "PKR"));

        // Simulate the migration backfill on a menu that already carried
        // unpublished changes before the column existed.
        var row = await _db.Menus.SingleAsync(x => x.Id == setup.Menu.Id);
        row.DraftChangedAtUtc = CatalogMenu.DraftChangedAtUnknown;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var check = await CheckAsync(setup.Menu.Id);
        Assert.True(check.HasUnpublishedChanges);
        Assert.Null(check.DraftChangedAtUtc);

        // A later edit must not invent a young age over older changes.
        AdvanceHours(10);
        await service.UpdateProductAsync(setup.Burger.Id,
            new UpdateCatalogProductRequest("Chicken Burger", null, null, 500m, "PKR"));
        Assert.Null((await CheckAsync(setup.Menu.Id)).DraftChangedAtUtc);

        // Publishing clears the sentinel; the next divergence stamps truly.
        await service.PublishMenuAsync(setup.Menu.Id);
        AdvanceHours(1);
        var editAt = Now;
        await service.UpdateProductAsync(setup.Burger.Id,
            new UpdateCatalogProductRequest("Chicken Burger", null, null, 525m, "PKR"));
        Assert.Equal(editAt, (await CheckAsync(setup.Menu.Id)).DraftChangedAtUtc);
    }

    [Fact]
    public async Task Change_list_is_bounded_with_exact_total()
    {
        var setup = await SetupAsync();
        // Seed a large unpublished draft directly (105 more placed foods):
        // the bound, not the write path, is under test.
        for (var i = 0; i < 105; i++)
        {
            var product = new CatalogProduct
            {
                Id = Guid.NewGuid(), TenantId = setup.TenantId, StoreId = setup.StoreId,
                Name = $"Food {i:000}", BasePrice = 100m, Currency = "PKR",
                IsActive = true, CreatedAtUtc = Now, CreatedBy = _actor
            };
            _db.Products.Add(product);
            _db.MenuItems.Add(new CatalogMenuItem
            {
                Id = Guid.NewGuid(), MenuId = setup.Menu.Id, SectionId = setup.Section.Id,
                ProductId = product.Id, DisplayOrder = i + 2, IsAvailable = true,
                DineIn = true, Takeaway = true, WhatsAppOrdering = true, Delivery = true,
                CreatedAtUtc = Now, CreatedBy = _actor
            });
        }
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var check = await CheckAsync(setup.Menu.Id);

        // 107 foods + 1 group, all Added; the list is bounded at 100 and
        // the total states the truncation exactly.
        Assert.Equal(108, check.TotalChangeCount);
        Assert.Equal(100, check.Changes!.Count);
    }

    [Fact]
    public async Task Size_renamed_and_repriced_names_both_details()
    {
        var setup = await SetupAsync();
        var service = Service();
        var regular = (await service.CreateVariantAsync(setup.Burger.Id,
            new CreateCatalogVariantRequest("Regular", Price: 300m))).Value!;
        await service.PublishMenuAsync(setup.Menu.Id);

        await service.UpdateVariantAsync(setup.Burger.Id, regular.Id,
            new UpdateCatalogVariantRequest("Medium", 320m, regular.DisplayOrder));

        var change = Assert.Single((await CheckAsync(setup.Menu.Id)).Changes!);
        Assert.Contains("Size renamed from 'Regular' to 'Medium'", change.Details!);
        Assert.Contains(change.Details!,
            d => d.Contains("Size 'Medium' price changed"));
    }

    [Fact]
    public async Task Choice_renamed_and_repriced_names_both_details()
    {
        var setup = await SetupAsync();
        var service = Service();
        var group = (await service.CreateModifierGroupAsync(setup.Burger.Id,
            new CreateCatalogModifierGroupRequest("Choose a drink", true, 1, 1,
                Choices: new[] { new CreateCatalogModifierRequest("Cola", PriceDelta: 60m) }))).Value!;
        await service.PublishMenuAsync(setup.Menu.Id);
        var choice = Assert.Single(group.Modifiers);

        await service.UpdateModifierAsync(setup.Burger.Id, group.Id, choice.Id,
            new UpdateCatalogModifierRequest("Pepsi", 80m, choice.DisplayOrder));

        var change = Assert.Single((await CheckAsync(setup.Menu.Id)).Changes!);
        Assert.Contains(
            "Choice in 'Choose a drink' renamed from 'Cola' to 'Pepsi'", change.Details!);
        Assert.Contains(change.Details!,
            d => d.Contains("Choice 'Pepsi' in 'Choose a drink' price changed"));
    }

    [Fact]
    public async Task Renaming_an_empty_unpublished_menu_starts_no_draft_age()
    {
        var setup = await SetupAsync();
        var service = Service();
        var empty = (await service.CreateMenuAsync(
            new CreateCatalogMenuRequest("Weekend"))).Value!;
        Assert.Null(empty.DraftChangedAtUtc);

        AdvanceHours(3);
        var renamed = await service.UpdateMenuAsync(empty.Id,
            new UpdateCatalogMenuRequest("Weekend specials", null, empty.DisplayOrder));

        Assert.True(renamed.IsSuccess, renamed.Failure?.Message);
        Assert.Equal("Weekend specials", renamed.Value!.Name);
        // Nothing is waiting to go live on an empty menu: no stamp.
        Assert.Null(renamed.Value.DraftChangedAtUtc);
        var detail = await service.GetMenuAsync(empty.Id);
        Assert.Null(detail.Value!.Menu.DraftChangedAtUtc);
        Assert.Null((await CheckAsync(empty.Id)).DraftChangedAtUtc);
    }
}
