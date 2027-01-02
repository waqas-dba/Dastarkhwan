using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Catalog.Tests.Support;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Prices smart batch (2027-01-02): copy / bulk / reset / restore one
/// branch's differences atomically, with full previous/current state
/// (Undo = Restore(Previous)), branch-manager narrowing, plan
/// fail-closed, and payload-bound idempotency.
/// </summary>
public sealed class CatalogBranchDifferencesBatchTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
    { Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogBranchDifferencesBatchTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(
            _testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private sealed class AssignedBranchGuard(Guid branchId, string[] permissions)
        : IBranchAccessGuard
    {
        public Task<bool> HasPermissionForBranchAsync(
            Guid b, string permission, bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(b == branchId && permissions.Contains(permission));
        public Task<bool> HasTenantPermissionAsync(
            string permission, bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<IReadOnlyList<Guid>?> AuthorizedBranchIdsAsync(
            string permission, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>?>(
                permissions.Contains(permission)
                    ? new[] { branchId } : Array.Empty<Guid>());
    }

    private CatalogService Owner(FakeEntitlementReader? entitlements = null) => new(
        _db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
        new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus,
        branches: _stores, entitlements: entitlements ?? new FakeEntitlementReader());

    private CatalogService BranchRole(Guid branchId, params string[] permissions) => new(
        _db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
        new FakeCatalogPermissionChecker(false, permissions), _tenantStatus,
        branches: _stores, entitlements: new FakeEntitlementReader(),
        branchGuard: new AssignedBranchGuard(branchId, permissions));

    private sealed record Setup(
        Guid TenantId, Guid MenuId, Guid Burgers, Guid Drinks,
        Guid BranchA, Guid BranchB, Guid BranchC,
        Guid BurgerItem, Guid FriesItem, Guid ColaItem, Guid PizzaItem,
        Guid MysteryItem, Guid SmallVariant, Guid LargeVariant, Guid Cheese);

    private async Task<Setup> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        var branchA = _stores.AddBranch(tenantId, store.StoreId, "a", "A", isMain: true);
        var branchB = _stores.AddBranch(tenantId, store.StoreId, "b", "B", isMain: false);
        var branchC = _stores.AddBranch(tenantId, store.StoreId, "c", "C", isMain: false);
        var owner = Owner();
        var menu = (await owner.GetDefaultMenuAsync()).Value!;
        var burgers = (await owner.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Burgers", 0))).Value!;
        var drinks = (await owner.CreateSectionAsync(menu.Id,
            new CreateCatalogMenuSectionRequest("Drinks", 1))).Value!;

        async Task<(Guid ProductId, Guid ItemId)> Food(
            string name, decimal? price, Guid sectionId)
        {
            var product = (await owner.CreateProductAsync(new CreateCatalogProductRequest(
                name, BasePrice: price, SectionId: sectionId))).Value!;
            var detail = (await owner.GetMenuAsync(menu.Id)).Value!;
            var item = detail.Items.Single(x => x.ProductId == product.Id);
            return (product.Id, item.Id);
        }

        var (_, burgerItem) = await Food("Burger", 800m, burgers.Id);
        var (_, friesItem) = await Food("Fries", 200m, burgers.Id);
        var (_, colaItem) = await Food("Cola", 100m, drinks.Id);
        var (pizzaId, pizzaItem) = await Food("Pizza", null, burgers.Id);
        var (_, mysteryItem) = await Food("Mystery", null, burgers.Id);
        var small = (await owner.CreateVariantAsync(pizzaId,
            new CreateCatalogVariantRequest("Small", 500m, 0))).Value!;
        var large = (await owner.CreateVariantAsync(pizzaId,
            new CreateCatalogVariantRequest("Large", 900m, 1))).Value!;
        var extras = (await owner.CreateModifierGroupAsync(pizzaId,
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 2))).Value!;
        var cheese = (await owner.CreateModifierAsync(pizzaId, extras.Id,
            new CreateCatalogModifierRequest("Extra Cheese", 80m))).Value!;
        return new Setup(tenantId, menu.Id, burgers.Id, drinks.Id,
            branchA.BranchId, branchB.BranchId, branchC.BranchId,
            burgerItem, friesItem, colaItem, pizzaItem, mysteryItem,
            small.Id, large.Id, cheese.Id);
    }

    private static BranchDifferencesBatchRequest Batch(
        Guid target, BranchDifferenceOperation operation, string? key = null,
        Guid? source = null, Guid? section = null,
        BranchDifferenceBulkKind? bulkKind = null, decimal? bulkValue = null,
        BranchDifferenceState? restore = null)
        => new(target, operation, source, section, bulkKind, bulkValue, restore,
            key ?? Guid.NewGuid().ToString("N"));

    private async Task SeedItem(Setup s, Guid branch, Guid item, decimal? price, bool available,
        string? soldOutMode = null)
        => Assert.True((await Owner().SetBranchOverrideAsync(s.MenuId, item, branch,
            new SetCatalogBranchOverrideRequest(price, available,
                SoldOutMode: soldOutMode))).IsSuccess);

    private async Task<BranchDifferenceState> StateAsync(Guid branch)
    {
        _db.ChangeTracker.Clear();
        return new BranchDifferenceState(
            (await _db.BranchItemOverrides.AsNoTracking()
                .Where(x => x.BranchId == branch).OrderBy(x => x.MenuItemId).ToListAsync())
                .Select(x => new BranchDifferenceItemState(x.MenuItemId, x.Price, x.IsAvailable, x.SoldOutUntilUtc))
                .ToArray(),
            (await _db.BranchVariantOverrides.AsNoTracking()
                .Where(x => x.BranchId == branch).OrderBy(x => x.VariantId).ToListAsync())
                .Select(x => new BranchDifferenceVariantState(x.VariantId, x.Price)).ToArray(),
            (await _db.BranchModifierOverrides.AsNoTracking()
                .Where(x => x.BranchId == branch).OrderBy(x => x.ModifierId).ToListAsync())
                .Select(x => new BranchDifferenceModifierState(x.ModifierId, x.PriceDelta))
                .ToArray());
    }

    private static void AssertStateEqual(
        BranchDifferenceState expected, BranchDifferenceState actual)
    {
        Assert.Equal(
            expected.Items.OrderBy(x => x.MenuItemId).ToArray(),
            actual.Items.OrderBy(x => x.MenuItemId).ToArray());
        Assert.Equal(
            expected.Variants.OrderBy(x => x.VariantId).ToArray(),
            actual.Variants.OrderBy(x => x.VariantId).ToArray());
        Assert.Equal(
            expected.Modifiers.OrderBy(x => x.ModifierId).ToArray(),
            actual.Modifiers.OrderBy(x => x.ModifierId).ToArray());
    }

    [Fact]
    public async Task Copy_ReplacesTargetDifferences_MenuUnchanged_FullPreviousCurrent()
    {
        var s = await SetupAsync();
        // Source B differences.
        await SeedItem(s, s.BranchB, s.BurgerItem, 850m, true);
        await SeedItem(s, s.BranchB, s.FriesItem, null, false);
        Assert.True((await Owner().SetBranchVariantPriceAsync(s.BranchB, s.SmallVariant,
            new SetCatalogBranchVariantPriceRequest(550m))).IsSuccess);
        Assert.True((await Owner().SetBranchModifierPriceAsync(s.BranchB, s.Cheese,
            new SetCatalogBranchModifierPriceRequest(100m))).IsSuccess);
        // Target A differences (to be replaced whole).
        await SeedItem(s, s.BranchA, s.BurgerItem, 700m, true);
        await SeedItem(s, s.BranchA, s.ColaItem, 120m, true);
        Assert.True((await Owner().SetBranchVariantPriceAsync(s.BranchA, s.LargeVariant,
            new SetCatalogBranchVariantPriceRequest(950m))).IsSuccess);
        Assert.True((await Owner().SetBranchModifierPriceAsync(s.BranchA, s.Cheese,
            new SetCatalogBranchModifierPriceRequest(90m))).IsSuccess);
        var sourceState = await StateAsync(s.BranchB);
        var targetBefore = await StateAsync(s.BranchA);

        var result = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Copy, source: s.BranchB));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        // burger update + fries create + cola clear + small create
        // + large clear + cheese update.
        Assert.Equal(6, result.Value!.Changed);
        AssertStateEqual(targetBefore, result.Value.Previous);
        AssertStateEqual(sourceState, result.Value.Current);
        AssertStateEqual(sourceState, await StateAsync(s.BranchA));
        AssertStateEqual(sourceState, await StateAsync(s.BranchB)); // source untouched
        Assert.Contains(s.BurgerItem, result.Value.ChangedMenuItemIds);
        Assert.Contains(s.ColaItem, result.Value.ChangedMenuItemIds);
        Assert.Contains(s.PizzaItem, result.Value.ChangedMenuItemIds);
        // Menu prices unchanged.
        _db.ChangeTracker.Clear();
        Assert.Equal(800m, (await _db.Products.SingleAsync(x => x.Name == "Burger")).BasePrice);
        // One audit row per changed leg, batch-tagged.
        Assert.Equal(6, await _db.AuditLogs.CountAsync(
            x => x.Reason != null && x.Reason.StartsWith("batch:copy")));
    }

    [Fact]
    public async Task BulkPercent_SectionScope_RoundsNearest10_SizedAndNotSoldAdjusted()
    {
        var s = await SetupAsync();
        await SeedItem(s, s.BranchA, s.BurgerItem, 850m, false); // not sold here
        Assert.True((await Owner().SetBranchModifierPriceAsync(s.BranchA, s.Cheese,
            new SetCatalogBranchModifierPriceRequest(100m))).IsSuccess);

        var result = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Bulk, section: s.Burgers,
                bulkKind: BranchDifferenceBulkKind.Percent, bulkValue: 10m));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        var current = result.Value!.Current;
        // 850 +10% = 935 -> nearest Rs.10 midpoint away = 940; still not sold.
        Assert.Equal(new BranchDifferenceItemState(s.BurgerItem, 940m, false),
            current.Items.Single(x => x.MenuItemId == s.BurgerItem));
        // Fries: menu 200 -> 220 difference created.
        Assert.Equal(new BranchDifferenceItemState(s.FriesItem, 220m, true),
            current.Items.Single(x => x.MenuItemId == s.FriesItem));
        // Cola is in Drinks: section scope leaves it same-as-menu.
        Assert.DoesNotContain(current.Items, x => x.MenuItemId == s.ColaItem);
        // Mystery has no price anywhere: skipped, never invented.
        Assert.DoesNotContain(current.Items, x => x.MenuItemId == s.MysteryItem);
        // Sized pizza: each size adjusted against its store size price.
        Assert.Equal(550m, current.Variants.Single(x => x.VariantId == s.SmallVariant).Price);
        Assert.Equal(990m, current.Variants.Single(x => x.VariantId == s.LargeVariant).Price);
        // Modifier differences are not bulk-adjusted.
        Assert.Equal(100m, current.Modifiers.Single().PriceDelta);
        Assert.Contains(s.PizzaItem, result.Value.ChangedMenuItemIds);
    }

    [Fact]
    public async Task BulkRupees_EqualMenuClearsPriceKeepsAvailability_ClampsAtZero()
    {
        var s = await SetupAsync();
        await SeedItem(s, s.BranchA, s.BurgerItem, 850m, false);
        await SeedItem(s, s.BranchA, s.FriesItem, 30m, true);

        var result = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Bulk,
                bulkKind: BranchDifferenceBulkKind.Rupees, bulkValue: -50m));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        var current = result.Value!.Current;
        // 850-50 = 800 = menu price: price leg cleared, not-sold kept.
        Assert.Equal(new BranchDifferenceItemState(s.BurgerItem, null, false),
            current.Items.Single(x => x.MenuItemId == s.BurgerItem));
        // 30-50 = -20 -> clamped to 0 (a real difference from menu 200).
        Assert.Equal(new BranchDifferenceItemState(s.FriesItem, 0m, true),
            current.Items.Single(x => x.MenuItemId == s.FriesItem));
        // Cola menu 100 -> 50.
        Assert.Equal(50m, current.Items.Single(x => x.MenuItemId == s.ColaItem).Price);
        // Sizes: 500->450, 900->850.
        Assert.Equal(450m, current.Variants.Single(x => x.VariantId == s.SmallVariant).Price);
        Assert.Equal(850m, current.Variants.Single(x => x.VariantId == s.LargeVariant).Price);
    }

    [Fact]
    public async Task BulkAndCopy_ValidationBounds()
    {
        var s = await SetupAsync();
        var owner = Owner();
        foreach (var (kind, value) in new[]
        {
            (BranchDifferenceBulkKind.Percent, -100m),
            (BranchDifferenceBulkKind.Percent, 1001m),
            (BranchDifferenceBulkKind.Rupees, 1_000_001m),
            (BranchDifferenceBulkKind.Rupees, -1_000_001m),
        })
        {
            var refused = await owner.ApplyBranchDifferencesBatchAsync(s.MenuId,
                Batch(s.BranchA, BranchDifferenceOperation.Bulk,
                    bulkKind: kind, bulkValue: value));
            Assert.False(refused.IsSuccess);
            Assert.Equal("catalog.validation", refused.Failure!.Code);
        }
        var sameBranch = await owner.ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Copy, source: s.BranchA));
        Assert.Equal("catalog.validation", sameBranch.Failure!.Code);
        var badSection = await owner.ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Bulk, section: Guid.NewGuid(),
                bulkKind: BranchDifferenceBulkKind.Percent, bulkValue: 10m));
        Assert.Equal("catalog.not_found", badSection.Failure!.Code);
        var noKey = await owner.ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Reset, key: " "));
        Assert.Equal("catalog.validation", noKey.Failure!.Code);
        Assert.Empty((await StateAsync(s.BranchA)).Items);
    }

    [Fact]
    public async Task Reset_ClearsScope_ThenRestorePrevious_IsExactUndo()
    {
        var s = await SetupAsync();
        await SeedItem(s, s.BranchA, s.BurgerItem, 850m, false);
        await SeedItem(s, s.BranchA, s.ColaItem, 120m, true);
        Assert.True((await Owner().SetBranchVariantPriceAsync(s.BranchA, s.SmallVariant,
            new SetCatalogBranchVariantPriceRequest(550m))).IsSuccess);
        Assert.True((await Owner().SetBranchModifierPriceAsync(s.BranchA, s.Cheese,
            new SetCatalogBranchModifierPriceRequest(100m))).IsSuccess);
        var before = await StateAsync(s.BranchA);

        var reset = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Reset));
        Assert.True(reset.IsSuccess, reset.Failure?.Message);
        Assert.Equal(4, reset.Value!.Changed);
        AssertStateEqual(before, reset.Value.Previous);
        Assert.Empty(reset.Value.Current.Items);
        Assert.Empty(reset.Value.Current.Variants);
        Assert.Empty(reset.Value.Current.Modifiers);
        AssertStateEqual(reset.Value.Current, await StateAsync(s.BranchA));

        var undo = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Restore,
                restore: reset.Value.Previous));
        Assert.True(undo.IsSuccess, undo.Failure?.Message);
        Assert.Equal(4, undo.Value!.Changed);
        AssertStateEqual(before, undo.Value.Current);
        AssertStateEqual(before, await StateAsync(s.BranchA));
    }

    [Fact]
    public async Task SoldOutTodayExpiry_CopyResetRestoreBulk_PreserveExactInstant()
    {
        var s = await SetupAsync();
        // 10:00 UTC = 15:00 Karachi; sold out today at B expires at
        // tomorrow shop midnight = 2027-01-02 19:00 UTC exactly.
        var expiry = new DateTime(2027, 1, 2, 19, 0, 0, DateTimeKind.Utc);
        await SeedItem(s, s.BranchB, s.BurgerItem, 850m, false,
            CatalogSoldOutModes.Today);
        _db.ChangeTracker.Clear();
        Assert.Equal(expiry, (await _db.BranchItemOverrides.AsNoTracking()
            .SingleAsync(x => x.BranchId == s.BranchB)).SoldOutUntilUtc);

        // Copy: the expiry rides the state into Current and the row.
        var copy = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Copy, source: s.BranchB));
        Assert.True(copy.IsSuccess, copy.Failure?.Message);
        Assert.Equal(expiry, copy.Value!.Current.Items
            .Single(x => x.MenuItemId == s.BurgerItem).SoldOutUntilUtc);
        _db.ChangeTracker.Clear();
        Assert.Equal(expiry, (await _db.BranchItemOverrides.AsNoTracking()
            .SingleAsync(x => x.BranchId == s.BranchA
                && x.MenuItemId == s.BurgerItem)).SoldOutUntilUtc);

        // Bulk price move on the sold-out leg keeps the exact expiry.
        var bulk = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Bulk, section: s.Burgers,
                bulkKind: BranchDifferenceBulkKind.Rupees, bulkValue: 50m));
        Assert.True(bulk.IsSuccess, bulk.Failure?.Message);
        Assert.Equal(expiry, bulk.Value!.Previous.Items
            .Single(x => x.MenuItemId == s.BurgerItem).SoldOutUntilUtc);
        Assert.Equal(expiry, bulk.Value.Current.Items
            .Single(x => x.MenuItemId == s.BurgerItem).SoldOutUntilUtc);
        _db.ChangeTracker.Clear();
        Assert.Equal(expiry, (await _db.BranchItemOverrides.AsNoTracking()
            .SingleAsync(x => x.BranchId == s.BranchA
                && x.MenuItemId == s.BurgerItem)).SoldOutUntilUtc);

        // Reset clears the row but Previous keeps the expiry, so the
        // Restore undo puts back the EXACT instant, not a recomputed one.
        var reset = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Reset));
        Assert.True(reset.IsSuccess, reset.Failure?.Message);
        Assert.Equal(expiry, reset.Value!.Previous.Items
            .Single(x => x.MenuItemId == s.BurgerItem).SoldOutUntilUtc);
        Assert.Empty((await StateAsync(s.BranchA)).Items);

        var undo = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Restore,
                key: "expiry-undo", restore: reset.Value.Previous));
        Assert.True(undo.IsSuccess, undo.Failure?.Message);
        Assert.Equal(expiry, undo.Value!.Current.Items
            .Single(x => x.MenuItemId == s.BurgerItem).SoldOutUntilUtc);
        _db.ChangeTracker.Clear();
        Assert.Equal(expiry, (await _db.BranchItemOverrides.AsNoTracking()
            .SingleAsync(x => x.BranchId == s.BranchA
                && x.MenuItemId == s.BurgerItem)).SoldOutUntilUtc);

        // The fingerprint binds the expiry: the same key with only the
        // expiry moved is a different payload, never a silent replay.
        var moved = reset.Value.Previous with
        {
            Items = reset.Value.Previous.Items
                .Select(x => x.MenuItemId == s.BurgerItem
                    ? x with { SoldOutUntilUtc = expiry.AddHours(1) } : x)
                .ToArray()
        };
        var conflict = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Restore,
                key: "expiry-undo", restore: moved));
        Assert.False(conflict.IsSuccess);
        Assert.Equal("catalog.idempotency_conflict", conflict.Failure!.Code);
    }

    [Fact]
    public async Task Restore_UnknownId_FailsWholeBatch_StateUnchanged()
    {
        var s = await SetupAsync();
        await SeedItem(s, s.BranchA, s.BurgerItem, 850m, true);
        var before = await StateAsync(s.BranchA);
        var restore = new BranchDifferenceState(
            new[]
            {
                new BranchDifferenceItemState(s.FriesItem, 250m, true),
                new BranchDifferenceItemState(Guid.NewGuid(), 100m, true),
            },
            Array.Empty<BranchDifferenceVariantState>(),
            Array.Empty<BranchDifferenceModifierState>());

        var result = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Restore, restore: restore));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.not_found", result.Failure!.Code);
        AssertStateEqual(before, await StateAsync(s.BranchA));
    }

    [Fact]
    public async Task Manager_AssignedTargetOk_UnassignedTargetOrSourceRefused_CashierRefused()
    {
        var s = await SetupAsync();
        var manager = BranchRole(s.BranchA,
            CatalogPermissionNames.Manage, CatalogPermissionNames.View);

        var own = await manager.ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Bulk,
                bulkKind: BranchDifferenceBulkKind.Rupees, bulkValue: 50m));
        Assert.True(own.IsSuccess, own.Failure?.Message);

        var otherTarget = await manager.ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchB, BranchDifferenceOperation.Reset));
        Assert.False(otherTarget.IsSuccess);
        Assert.Equal("catalog.forbidden", otherTarget.Failure!.Code);

        var otherSource = await manager.ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Copy, source: s.BranchB));
        Assert.False(otherSource.IsSuccess);
        Assert.Equal("catalog.forbidden", otherSource.Failure!.Code);

        var cashier = BranchRole(s.BranchA, CatalogPermissionNames.View);
        var cashierResult = await cashier.ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Reset));
        Assert.False(cashierResult.IsSuccess);
        Assert.Equal("catalog.forbidden", cashierResult.Failure!.Code);
    }

    [Fact]
    public async Task PlanWithoutDigitalMenu_RefusedFailClosed()
    {
        var s = await SetupAsync();
        await SeedItem(s, s.BranchA, s.BurgerItem, 850m, true);
        var before = await StateAsync(s.BranchA);

        var result = await Owner(new FakeEntitlementReader(granted: false))
            .ApplyBranchDifferencesBatchAsync(s.MenuId,
                Batch(s.BranchA, BranchDifferenceOperation.Reset));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.entitlement_not_configured", result.Failure!.Code);
        AssertStateEqual(before, await StateAsync(s.BranchA));
    }

    [Fact]
    public async Task IdempotentReplay_ReturnsOriginalWithoutReapplying_KeyConflict409()
    {
        var s = await SetupAsync();
        var request = Batch(s.BranchA, BranchDifferenceOperation.Bulk,
            key: "batch-key-1",
            bulkKind: BranchDifferenceBulkKind.Rupees, bulkValue: 50m);

        var first = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId, request);
        Assert.True(first.IsSuccess, first.Failure?.Message);
        var afterFirst = await StateAsync(s.BranchA);
        var auditsAfterFirst = await _db.AuditLogs.CountAsync(
            x => x.Reason != null && x.Reason.StartsWith("batch:bulk"));

        var replay = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId, request);
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        Assert.Equal(first.Value!.Changed, replay.Value!.Changed);
        AssertStateEqual(first.Value.Previous, replay.Value.Previous);
        AssertStateEqual(first.Value.Current, replay.Value.Current);
        // Not re-applied: prices did not move another Rs. 50, no new audit.
        AssertStateEqual(afterFirst, await StateAsync(s.BranchA));
        Assert.Equal(auditsAfterFirst, await _db.AuditLogs.CountAsync(
            x => x.Reason != null && x.Reason.StartsWith("batch:bulk")));
        Assert.Equal(1, await _db.BranchDifferenceBatches.CountAsync());

        var conflict = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Bulk, key: "batch-key-1",
                bulkKind: BranchDifferenceBulkKind.Rupees, bulkValue: 60m));
        Assert.False(conflict.IsSuccess);
        Assert.Equal("catalog.idempotency_conflict", conflict.Failure!.Code);
        Assert.Equal(409, conflict.Failure.HttpStatus);
        AssertStateEqual(afterFirst, await StateAsync(s.BranchA));
    }

    [Fact]
    public async Task AtomicFailure_BadOrForeignSource_TargetUnchanged_KeyNotRecorded()
    {
        var s = await SetupAsync();
        await SeedItem(s, s.BranchA, s.BurgerItem, 850m, true);
        await SeedItem(s, s.BranchB, s.BurgerItem, 900m, true);
        var before = await StateAsync(s.BranchA);
        // A branch of another tenant: foreign ≡ missing.
        var otherTenant = Guid.NewGuid();
        var otherStore = _stores.AddStore(otherTenant);
        var foreign = _stores.AddBranch(otherTenant, otherStore.StoreId);

        foreach (var source in new[] { Guid.NewGuid(), foreign.BranchId })
        {
            var failed = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
                Batch(s.BranchA, BranchDifferenceOperation.Copy,
                    key: "copy-key", source: source));
            Assert.False(failed.IsSuccess);
            Assert.Equal("catalog.not_found", failed.Failure!.Code);
            AssertStateEqual(before, await StateAsync(s.BranchA));
        }
        // The failed attempts recorded nothing: the same key with a valid
        // source applies normally.
        Assert.Equal(0, await _db.BranchDifferenceBatches.CountAsync());
        var applied = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Copy,
                key: "copy-key", source: s.BranchB));
        Assert.True(applied.IsSuccess, applied.Failure?.Message);
        Assert.Equal(900m, (await StateAsync(s.BranchA)).Items.Single().Price);
    }

    // ---- Grouped menu activity: one event per batch, replay-safe ----

    private async Task<int> ActivityCountAsync()
    {
        _db.ChangeTracker.Clear();
        return await _db.MenuActivityEvents.CountAsync();
    }

    private async Task<CoreKit.Catalog.Domain.CatalogMenuActivityEvent>
        SingleActivityAsync(string title)
    {
        _db.ChangeTracker.Clear();
        return await _db.MenuActivityEvents.AsNoTracking()
            .SingleAsync(x => x.Title == title);
    }

    [Fact]
    public async Task Copy_EmitsOneGroupedActivity_ReplayDoesNotDuplicate()
    {
        var s = await SetupAsync();
        await SeedItem(s, s.BranchB, s.BurgerItem, 850m, true);
        await SeedItem(s, s.BranchB, s.FriesItem, null, false);
        await SeedItem(s, s.BranchA, s.ColaItem, 120m, true);
        var before = await ActivityCountAsync();
        var request = Batch(s.BranchA, BranchDifferenceOperation.Copy,
            key: "copy-activity", source: s.BranchB);

        var result = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId, request);

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(3, result.Value!.Changed);
        // Exactly ONE grouped event for the whole batch, not one per leg.
        Assert.Equal(before + 1, await ActivityCountAsync());
        var row = await SingleActivityAsync("Copy differences");
        Assert.Equal("prices", row.Category);
        Assert.Equal(s.BranchA, row.BranchId);
        Assert.Equal("A", row.BranchName);
        Assert.Equal("Copied from B to A", row.Detail);
        Assert.Equal(result.Value.Changed, row.BatchCount);
        Assert.True(row.IsLive);
        Assert.False(row.Risk);
        Assert.Equal("prices", row.TargetKind);
        Assert.Equal(s.BranchA, row.TargetBranchId);
        Assert.Equal(_actor, row.ActorId);

        var replay = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId, request);
        Assert.True(replay.IsSuccess, replay.Failure?.Message);
        Assert.Equal(before + 1, await ActivityCountAsync()); // no duplicate
    }

    [Fact]
    public async Task Reset_EmitsGroupedActivity_AndRestoreUndoToo()
    {
        var s = await SetupAsync();
        await SeedItem(s, s.BranchA, s.BurgerItem, 850m, false);
        Assert.True((await Owner().SetBranchVariantPriceAsync(s.BranchA, s.SmallVariant,
            new SetCatalogBranchVariantPriceRequest(550m))).IsSuccess);
        var before = await ActivityCountAsync();

        var reset = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Reset));
        Assert.True(reset.IsSuccess, reset.Failure?.Message);
        Assert.Equal(before + 1, await ActivityCountAsync());
        var resetRow = await SingleActivityAsync("Reset branch differences");
        Assert.Equal("prices", resetRow.Category);
        Assert.Equal(s.BranchA, resetRow.BranchId);
        Assert.Equal(reset.Value!.Changed, resetRow.BatchCount);
        Assert.True(resetRow.IsLive);
        Assert.False(resetRow.Risk);
        Assert.Equal("prices", resetRow.TargetKind);
        Assert.Equal(s.BranchA, resetRow.TargetBranchId);

        var undo = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Restore,
                restore: reset.Value.Previous));
        Assert.True(undo.IsSuccess, undo.Failure?.Message);
        Assert.Equal(before + 2, await ActivityCountAsync());
        var undoRow = await SingleActivityAsync("Restore branch differences");
        Assert.Equal("prices", undoRow.Category);
        Assert.Equal(undo.Value!.Changed, undoRow.BatchCount);
        Assert.True(undoRow.IsLive);
        Assert.False(undoRow.Risk);
        Assert.Equal(s.BranchA, undoRow.TargetBranchId);
    }

    [Fact]
    public async Task Bulk_ToRsZero_IsRiskActivity()
    {
        var s = await SetupAsync();
        var before = await ActivityCountAsync();

        var result = await Owner().ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Bulk,
                bulkKind: BranchDifferenceBulkKind.Rupees, bulkValue: -1000m));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal(before + 1, await ActivityCountAsync());
        var row = await SingleActivityAsync("Bulk price change");
        Assert.Equal(result.Value!.Changed, row.BatchCount);
        Assert.True(row.Risk); // resulting prices land on Rs 0
        Assert.True(row.IsLive);
        Assert.Equal(s.BranchA, row.TargetBranchId);
    }

    [Fact]
    public async Task Bulk_LargeBatch_IsRisk_EvenWithoutPriceJump()
    {
        var s = await SetupAsync();
        var owner = Owner();
        for (var i = 0; i < 17; i++)
            Assert.True((await owner.CreateProductAsync(
                new CreateCatalogProductRequest($"Extra {i}", BasePrice: 300m,
                    SectionId: s.Burgers))).IsSuccess);
        var before = await ActivityCountAsync();

        var result = await owner.ApplyBranchDifferencesBatchAsync(s.MenuId,
            Batch(s.BranchA, BranchDifferenceOperation.Bulk,
                bulkKind: BranchDifferenceBulkKind.Rupees, bulkValue: 10m));

        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.True(result.Value!.Changed >= 20, $"changed={result.Value.Changed}");
        Assert.Equal(before + 1, await ActivityCountAsync());
        var row = await SingleActivityAsync("Bulk price change");
        Assert.Equal(result.Value.Changed, row.BatchCount);
        Assert.True(row.Risk); // >= 20 legs, though every jump is small
    }
}
