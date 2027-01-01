using CoreKit.Access.Contracts;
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
/// Seasonal Ramadan group + single-menu facade Phase 2 + role x
/// subscription enforcement on that surface:
///  • group ShowFrom/ShowTo hides at READ time in the shop timezone
///    (public/staff/trusted), order codes keep positions, resolve and
///    validate refuse outside the window;
///  • merged foods/groups over legacy menus, publish-all-serving
///    atomic (all live or none), never-published legacy menus skipped;
///  • owner (tenant) vs manager (assigned branch only: overrides own
///    branch, publish-all tenant-only) vs cashier/waiter (staff menu
///    own branch, no catalog writes) vs kitchen (no menu surface);
///  • Basic (digital menu + deals + phone, no kitchen board / no
///    advanced reports) publishes fine — those gates belong to their
///    own surfaces and never block the menu; a plan without deals
///    cannot publish a NEW deal; no-plan cannot write/publish and the
///    public menu serves nothing; a branch beyond the plan limit was
///    never created, so its override answers not-found (fail closed).
/// </summary>
public sealed class CatalogSeasonalSingleMenuRolePlanTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2027, 1, 15, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeSubscriptionEntitlementReader _resolverEntitlements = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogSeasonalSingleMenuRolePlanTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private sealed class AssignedBranchGuard(Guid branchId, string[] permissions) : IBranchAccessGuard
    {
        // Permission-aware like the real guard: the assigned branch is
        // authorized only for permissions the role actually holds there
        // (a cashier's orders.* must not unlock catalog.view surfaces).
        public Task<bool> HasPermissionForBranchAsync(Guid b, string permission, bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(b == branchId && permissions.Contains(permission));
        public Task<bool> HasTenantPermissionAsync(string permission, bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<IReadOnlyList<Guid>?> AuthorizedBranchIdsAsync(string permission, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>?>(
                permissions.Contains(permission) ? new[] { branchId } : Array.Empty<Guid>());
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

    private CatalogResolver Resolver() => new(_db, _lookup, _resolverEntitlements, _stores, time: _time);

    private sealed record Setup(Guid TenantId, Guid StoreId, Guid MenuId, Guid BranchA, Guid BranchB);

    private async Task<Setup> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        _lookup.AddStore(tenantId, store.StoreId, "al-noor", "Al Noor");
        var branchA = _stores.AddBranch(tenantId, store.StoreId, "main", "Main", isMain: true);
        var branchB = _stores.AddBranch(tenantId, store.StoreId, "second", "Second", isMain: false);
        _lookup.AddBranch("al-noor", branchA.BranchId, "main", "Main");
        _lookup.AddBranch("al-noor", branchB.BranchId, "second", "Second", isMain: false);
        _resolverEntitlements.GrantBoolean(tenantId, StoreFeatureKeys.DigitalMenu);
        var menu = (await Owner().GetDefaultMenuAsync()).Value!;
        return new Setup(tenantId, store.StoreId, menu.Id, branchA.BranchId, branchB.BranchId);
    }

    private async Task<(CatalogProductDto Product, CatalogMenuItemDto Item)> AddFoodAsync(
        Guid menuId, Guid sectionId, string name, decimal price)
    {
        var service = Owner();
        var product = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest(name, BasePrice: price))).Value!;
        var item = (await service.AddMenuItemAsync(menuId,
            new CreateCatalogMenuItemRequest(product.Id, sectionId))).Value!;
        return (product, item);
    }

    [Fact]
    public async Task SeasonalGroup_HidesOutsideWindow_ShopTimezone_AndRefusesOrdering()
    {
        var s = await SetupAsync();
        var owner = Owner();
        var burgers = (await owner.CreateSectionAsync(s.MenuId,
            new CreateCatalogMenuSectionRequest("Burgers", 0))).Value!;
        var ramadan = (await owner.CreateSectionAsync(s.MenuId,
            new CreateCatalogMenuSectionRequest("Ramadan", 1,
                new DateOnly(2027, 2, 18), new DateOnly(2027, 3, 19)))).Value!;
        Assert.Equal(new DateOnly(2027, 2, 18), ramadan.ShowFrom);
        var (_, burgerItem) = await AddFoodAsync(s.MenuId, burgers.Id, "Burger", 450m);
        var (_, iftarItem) = await AddFoodAsync(s.MenuId, ramadan.Id, "Iftar Platter", 999m);
        Assert.True((await owner.PublishMenuAsync(s.MenuId)).IsSuccess);
        var resolver = Resolver();

        // Before the window (shop date 2027-01-15): group absent.
        var before = await resolver.GetPublicMenuAsync("al-noor");
        Assert.DoesNotContain(before!.Sections, x => x.Name == "Ramadan");
        var burgerCodeBefore = Assert.Single(
            Assert.Single(before.Sections, x => x.Name == "Burgers").Items).OrderCode;

        // UTC 2027-02-17 18:00 = Karachi 23:00 on the 17th: still hidden.
        _time.Now = new DateTimeOffset(2027, 2, 17, 18, 0, 0, TimeSpan.Zero);
        var eve = await resolver.GetPublicMenuAsync("al-noor");
        Assert.DoesNotContain(eve!.Sections, x => x.Name == "Ramadan");

        // UTC 2027-02-17 20:00 = Karachi 2027-02-18 01:00: shows.
        _time.Now = new DateTimeOffset(2027, 2, 17, 20, 0, 0, TimeSpan.Zero);
        var during = await resolver.GetPublicMenuAsync("al-noor");
        var iftar = Assert.Single(
            Assert.Single(during!.Sections, x => x.Name == "Ramadan").Items);
        // Regular item code never shifts at the season boundary.
        Assert.Equal(burgerCodeBefore, Assert.Single(
            Assert.Single(during.Sections, x => x.Name == "Burgers").Items).OrderCode);
        var resolved = await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
            s.TenantId, s.StoreId, null,
            new[] { new CatalogPublicOrderLineRequest(iftar.OrderCode, null, Array.Empty<string>(), 1) }));
        Assert.True(resolved.IsResolved, resolved.FailureCode);
        var valid = await resolver.ValidateAsync(new CatalogOrderValidationRequest(
            s.TenantId, s.StoreId, null, CatalogChannel.Takeaway,
            new[] { new CatalogOrderLineRequest(iftarItem.Id, null, Array.Empty<Guid>(), 1) }));
        Assert.True(valid.IsValid, valid.FailureCode);

        // After the window: hidden again, code + Guid ordering refused,
        // staff menu hides it too.
        _time.Now = new DateTimeOffset(2027, 3, 20, 10, 0, 0, TimeSpan.Zero);
        var after = await resolver.GetPublicMenuAsync("al-noor");
        Assert.DoesNotContain(after!.Sections, x => x.Name == "Ramadan");
        var staleResolve = await resolver.ResolveAsync(new CatalogPublicOrderResolutionRequest(
            s.TenantId, s.StoreId, null,
            new[] { new CatalogPublicOrderLineRequest(iftar.OrderCode, null, Array.Empty<string>(), 1) }));
        Assert.False(staleResolve.IsResolved);
        var refused = await resolver.ValidateAsync(new CatalogOrderValidationRequest(
            s.TenantId, s.StoreId, null, CatalogChannel.Takeaway,
            new[] { new CatalogOrderLineRequest(iftarItem.Id, null, Array.Empty<Guid>(), 1) }));
        Assert.False(refused.IsValid);
        Assert.Equal("catalog.item_unavailable", refused.FailureCode);
        var staff = await Owner().GetStaffPublishedMenuAsync(s.BranchA);
        Assert.True(staff.IsSuccess);
        Assert.DoesNotContain(staff.Value!.Sections, x => x.Name == "Ramadan");
        Assert.Contains(staff.Value.Sections, x => x.Name == "Burgers");
        _ = burgerItem;
    }

    [Fact]
    public async Task SeasonalWindow_InvalidRangeRefused_UpdateClearsWindow()
    {
        var s = await SetupAsync();
        var owner = Owner();
        var bad = await owner.CreateSectionAsync(s.MenuId,
            new CreateCatalogMenuSectionRequest("Ramadan", 0,
                new DateOnly(2027, 3, 19), new DateOnly(2027, 2, 18)));
        Assert.False(bad.IsSuccess);
        Assert.Equal("catalog.validation", bad.Failure!.Code);

        var section = (await owner.CreateSectionAsync(s.MenuId,
            new CreateCatalogMenuSectionRequest("Ramadan", 0,
                new DateOnly(2027, 2, 18), new DateOnly(2027, 3, 19)))).Value!;
        var cleared = await owner.UpdateSectionAsync(s.MenuId, section.Id,
            new UpdateCatalogMenuSectionRequest("Ramadan", 0, section.ConcurrencyStamp));
        Assert.True(cleared.IsSuccess);
        Assert.Null(cleared.Value!.ShowFrom);
        Assert.Null(cleared.Value.ShowTo);
    }

    [Fact]
    public async Task MergedMenu_MergesLegacyMenusGroupsAndFoods()
    {
        var s = await SetupAsync();
        var owner = Owner();
        var ramadanA = (await owner.CreateSectionAsync(s.MenuId,
            new CreateCatalogMenuSectionRequest("Ramadan", 0,
                new DateOnly(2027, 2, 18), new DateOnly(2027, 3, 19)))).Value!;
        var (iftar, itemA) = await AddFoodAsync(s.MenuId, ramadanA.Id, "Iftar Platter", 999m);
        await owner.SetBranchOverrideAsync(s.MenuId, itemA.Id, s.BranchA,
            new SetCatalogBranchOverrideRequest(899m, true));

        var legacy = (await owner.CreateMenuAsync(
            new CreateCatalogMenuRequest("Old Menu"))).Value!;
        var ramadanB = (await owner.CreateSectionAsync(legacy.Id,
            new CreateCatalogMenuSectionRequest("ramadan", 0,
                new DateOnly(2027, 2, 18), new DateOnly(2027, 3, 19)))).Value!;
        await owner.AddMenuItemAsync(legacy.Id,
            new CreateCatalogMenuItemRequest(iftar.Id, ramadanB.Id));

        var merged = await owner.GetMergedMenuAsync();
        Assert.True(merged.IsSuccess);
        var group = Assert.Single(merged.Value!.Groups);
        Assert.Equal(2, group.SectionIds.Count);
        Assert.True(group.WindowsAgree);
        Assert.Equal(new DateOnly(2027, 2, 18), group.ShowFrom);
        var food = Assert.Single(merged.Value.Foods);
        Assert.Equal(iftar.Id, food.Product.Id);
        Assert.Equal(2, food.Placements.Count);
        Assert.Single(food.BranchOverrides);
        Assert.Equal(2, merged.Value.LegacyMenus.Count);
    }

    [Fact]
    public async Task PublishAllServing_AtomicFailurePublishesNone_ThenPublishesAll()
    {
        var s = await SetupAsync();
        var owner = Owner();
        var burgers = (await owner.CreateSectionAsync(s.MenuId,
            new CreateCatalogMenuSectionRequest("Burgers", 0))).Value!;
        await AddFoodAsync(s.MenuId, burgers.Id, "Burger", 450m);

        // Second legacy menu, published once (serving), then broken.
        var legacy = (await owner.CreateMenuAsync(
            new CreateCatalogMenuRequest("Branch Menu"))).Value!;
        var legacySection = (await owner.CreateSectionAsync(legacy.Id,
            new CreateCatalogMenuSectionRequest("Burgers", 0))).Value!;
        await AddFoodAsync(legacy.Id, legacySection.Id, "Fries", 200m);
        Assert.True((await owner.PublishMenuAsync(legacy.Id)).IsSuccess);
        var unpriced = (await CatalogSeed.CreateProductAsync(owner,
            new CreateCatalogProductRequest("Mystery"))).Value!;
        await owner.AddMenuItemAsync(legacy.Id,
            new CreateCatalogMenuItemRequest(unpriced.Id, legacySection.Id));

        // Never-published legacy draft: skipped, never put live.
        var draft = (await owner.CreateMenuAsync(
            new CreateCatalogMenuRequest("Draft Menu"))).Value!;

        var failed = await owner.PublishAllServingAsync();
        Assert.False(failed.IsSuccess);
        Assert.Equal("catalog.publish_validation_failed", failed.Failure!.Code);
        // Atomic: the good default menu did NOT publish either.
        var defaultMenu = await owner.GetMenuAsync(s.MenuId);
        Assert.False(defaultMenu.Value!.Menu.IsPublished);

        // Fix the price; now both serving menus publish together.
        await owner.UpdateProductAsync(unpriced.Id,
            new UpdateCatalogProductRequest("Mystery", null, null, 100m, "PKR"));
        var published = await owner.PublishAllServingAsync();
        Assert.True(published.IsSuccess);
        Assert.Contains(published.Value!.Menus,
            m => m.MenuId == s.MenuId && m.Outcome == "published");
        Assert.Contains(published.Value.Menus,
            m => m.MenuId == legacy.Id && m.Outcome == "published");
        Assert.Contains(published.Value.Menus,
            m => m.MenuId == draft.Id && m.Outcome == "skipped_not_serving");

        // Second run: unchanged, no version bump (order codes stable).
        var again = await owner.PublishAllServingAsync();
        Assert.True(again.IsSuccess);
        Assert.All(again.Value!.Menus.Where(m => m.Outcome != "skipped_not_serving"),
            m => Assert.Equal("unchanged", m.Outcome));
    }

    [Fact]
    public async Task Manager_AssignedBranchOnly_OverridesFiltered_PublishAllTenantOnly()
    {
        var s = await SetupAsync();
        var owner = Owner();
        var burgers = (await owner.CreateSectionAsync(s.MenuId,
            new CreateCatalogMenuSectionRequest("Burgers", 0))).Value!;
        var (_, item) = await AddFoodAsync(s.MenuId, burgers.Id, "Burger", 450m);
        await owner.SetBranchOverrideAsync(s.MenuId, item.Id, s.BranchB,
            new SetCatalogBranchOverrideRequest(500m, true));

        var manager = BranchRole(s.BranchA, CatalogPermissionNames.View, CatalogPermissionNames.Manage);
        // Own branch price/selling override: allowed.
        var own = await manager.SetBranchOverrideAsync(s.MenuId, item.Id, s.BranchA,
            new SetCatalogBranchOverrideRequest(399m, true));
        Assert.True(own.IsSuccess);
        // Other branch: forbidden, price and selling legs alike.
        var otherPrice = await manager.SetBranchOverrideAsync(s.MenuId, item.Id, s.BranchB,
            new SetCatalogBranchOverrideRequest(1m, true));
        Assert.False(otherPrice.IsSuccess);
        Assert.Equal(403, otherPrice.Failure!.HttpStatus);
        var otherSelling = await manager.ClearBranchOverrideAsync(s.MenuId, item.Id, s.BranchB);
        Assert.False(otherSelling.IsSuccess);
        // Publish-all is tenant-wide: manager cannot put the shop live.
        var publishAll = await manager.PublishAllServingAsync();
        Assert.False(publishAll.IsSuccess);
        Assert.Equal(403, publishAll.Failure!.HttpStatus);
        // Seasonal group edit is a global menu write: tenant-only.
        var seasonal = await manager.UpdateSectionAsync(s.MenuId, burgers.Id,
            new UpdateCatalogMenuSectionRequest("Burgers", 0, null,
                new DateOnly(2027, 2, 18), new DateOnly(2027, 3, 19)));
        Assert.False(seasonal.IsSuccess);
        // Merged read works, overrides filtered to the assigned branch.
        var merged = await manager.GetMergedMenuAsync();
        Assert.True(merged.IsSuccess);
        var overrides = Assert.Single(merged.Value!.Foods).BranchOverrides;
        Assert.All(overrides, o => Assert.Equal(s.BranchA, o.BranchId));
    }

    [Fact]
    public async Task CashierWaiter_StaffMenuOwnBranchOnly_KitchenNoMenuSurface()
    {
        var s = await SetupAsync();
        var owner = Owner();
        var burgers = (await owner.CreateSectionAsync(s.MenuId,
            new CreateCatalogMenuSectionRequest("Burgers", 0))).Value!;
        var (_, item) = await AddFoodAsync(s.MenuId, burgers.Id, "Burger", 450m);
        Assert.True((await owner.PublishMenuAsync(s.MenuId)).IsSuccess);

        foreach (var role in new[] { "orders.create", "orders.update" })
        {
            var staff = BranchRole(s.BranchA, role, "orders.view");
            Assert.True((await staff.GetStaffPublishedMenuAsync(s.BranchA)).IsSuccess);
            var otherBranch = await staff.GetStaffPublishedMenuAsync(s.BranchB);
            Assert.False(otherBranch.IsSuccess);
            Assert.Equal(403, otherBranch.Failure!.HttpStatus);
            Assert.False((await staff.GetMergedMenuAsync()).IsSuccess);
            Assert.False((await staff.PublishAllServingAsync()).IsSuccess);
            Assert.False((await staff.SetBranchOverrideAsync(s.MenuId, item.Id, s.BranchA,
                new SetCatalogBranchOverrideRequest(1m, true))).IsSuccess);
        }

        var kitchen = BranchRole(s.BranchA, "kitchen.view", "kitchen.update");
        Assert.False((await kitchen.GetStaffPublishedMenuAsync(s.BranchA)).IsSuccess);
        Assert.False((await kitchen.GetMergedMenuAsync()).IsSuccess);
        Assert.False((await kitchen.PublishAllServingAsync()).IsSuccess);
    }

    [Fact]
    public async Task PlanMatrix_BasicPublishesWithoutKitchenOrAdvanced_NoDealsPlanRefusesNewDeal_NoPlanRefusesWrites()
    {
        var s = await SetupAsync();
        var burgers = (await Owner().CreateSectionAsync(s.MenuId,
            new CreateCatalogMenuSectionRequest("Burgers", 0))).Value!;
        var (burger, _) = await AddFoodAsync(s.MenuId, burgers.Id, "Burger", 450m);
        var (drink, _) = await AddFoodAsync(s.MenuId, burgers.Id, "Drink", 100m);

        // Basic: digital menu + deals + phone alerts ON, kitchen board
        // and advanced reports OFF — menu publish must not care.
        var basic = new FakeEntitlementReader();
        basic.DeniedKeys.Add("kitchen.display");
        basic.DeniedKeys.Add(StoreFeatureKeys.ReportsAdvanced);
        var deal = await CatalogSeed.CreateProductAsync(Owner(basic), new CreateCatalogProductRequest(
            "Family Deal", BasePrice: 900m, IsDeal: true,
            DealComponents: new[]
            {
                new CatalogDealComponentRequest(burger.Id, 2),
                new CatalogDealComponentRequest(drink.Id, 1)
            }));
        Assert.True(deal.IsSuccess);
        await Owner(basic).AddMenuItemAsync(s.MenuId,
            new CreateCatalogMenuItemRequest(deal.Value!.Id, burgers.Id));
        Assert.True((await Owner(basic).PublishAllServingAsync()).IsSuccess);

        // Plan without deals: publishing a NEW deal refuses whole.
        var noDeals = new FakeEntitlementReader();
        noDeals.DeniedKeys.Add(StoreFeatureKeys.CatalogDeals);
        var deal2 = await CatalogSeed.CreateProductAsync(Owner(), new CreateCatalogProductRequest(
            "Second Deal", BasePrice: 800m, IsDeal: true,
            DealComponents: new[]
            {
                new CatalogDealComponentRequest(burger.Id, 1),
                new CatalogDealComponentRequest(drink.Id, 1)
            }));
        Assert.True(deal2.IsSuccess);
        await Owner().AddMenuItemAsync(s.MenuId,
            new CreateCatalogMenuItemRequest(deal2.Value!.Id, burgers.Id));
        var refused = await Owner(noDeals).PublishAllServingAsync();
        Assert.False(refused.IsSuccess);
        Assert.Equal("catalog.deals_not_entitled", refused.Failure!.Code);

        // No plan: writes/publish refuse fail-closed; merged read of
        // the existing menu stays open; public menu serves nothing
        // without the digital-menu entitlement.
        var noPlan = Owner(new FakeEntitlementReader(granted: false));
        Assert.False((await noPlan.PublishAllServingAsync()).IsSuccess);
        Assert.False((await noPlan.UpdateSectionAsync(s.MenuId, burgers.Id,
            new UpdateCatalogMenuSectionRequest("Burgers", 0, null,
                new DateOnly(2027, 2, 18), new DateOnly(2027, 3, 19)))).IsSuccess);
        Assert.True((await noPlan.GetMergedMenuAsync()).IsSuccess);
        var noPlanResolver = new CatalogResolver(
            _db, _lookup, new FakeSubscriptionEntitlementReader(), _stores, time: _time);
        Assert.Null(await noPlanResolver.GetPublicMenuAsync("al-noor"));
    }

    [Fact]
    public async Task BranchLimitFailClosed_OverrideForBranchNeverCreated_NotFound()
    {
        var s = await SetupAsync();
        var owner = Owner();
        var burgers = (await owner.CreateSectionAsync(s.MenuId,
            new CreateCatalogMenuSectionRequest("Burgers", 0))).Value!;
        var (_, item) = await AddFoodAsync(s.MenuId, burgers.Id, "Burger", 450m);
        // A branch beyond store.max_branches was never created (Store
        // refuses creation fail-closed); naming it here is not-found,
        // never a silently created override.
        var ghostBranch = Guid.NewGuid();
        var result = await owner.SetBranchOverrideAsync(s.MenuId, item.Id, ghostBranch,
            new SetCatalogBranchOverrideRequest(399m, true));
        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.not_found", result.Failure!.Code);
        Assert.False(await _db.BranchItemOverrides.AnyAsync(x => x.BranchId == ghostBranch));
    }
}
