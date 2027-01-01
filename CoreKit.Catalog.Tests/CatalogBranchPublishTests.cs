using CoreKit.Access.Contracts;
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
/// Branch-manager auto-live publish (owner 2027-01-01): a branch-scoped
/// catalog.manage caller may republish an already-live menu only when the
/// draft differs from the live snapshot solely in their own branches'
/// exception legs (item override, size price, choice price). Structure
/// changes, another branch's pending exception, an unpublished menu, a
/// menu serving none of their branches, and no-manage callers all answer
/// the plain catalog.forbidden 403; the tenant path and unpublish are
/// unchanged. The branch manager here is the D-153 shape: ambient
/// catalog.manage passes (selected-branch union), tenant-scope manage
/// denies, the guard names exactly the managed branches.
/// </summary>
public sealed class CatalogBranchPublishTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogBranchPublishTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    /// <summary>Branch-only catalog.manage holder for the named branches;
    /// tenant-scope manage always denies.</summary>
    private sealed class BranchManageGuard(params Guid[] managedBranchIds) : IBranchAccessGuard
    {
        public Task<bool> HasPermissionForBranchAsync(Guid branchId, string permission, bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(managedBranchIds.Contains(branchId));
        public Task<bool> HasTenantPermissionAsync(string permission, bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<IReadOnlyList<Guid>?> AuthorizedBranchIdsAsync(string permission, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>?>(managedBranchIds);
    }

    private CatalogService OwnerService() => new(
        _db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
        new FakeCatalogPermissionChecker(allowAll: true), _tenantStatus,
        branches: _stores, entitlements: new FakeEntitlementReader());

    private CatalogService BranchManagerService(params Guid[] managedBranchIds) => new(
        _db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
        // Ambient union: the selected branch's catalog.manage/view.
        new FakeCatalogPermissionChecker(false,
            CatalogPermissionNames.Manage, CatalogPermissionNames.View),
        _tenantStatus, branches: _stores, entitlements: new FakeEntitlementReader(),
        branchGuard: new BranchManageGuard(managedBranchIds));

    private sealed record Scenario(
        Guid MenuId, Guid ItemId, Guid ProductId, Guid VariantId, Guid ModifierId,
        Guid OwnBranch, Guid OtherBranch);

    /// <summary>Store with own + other branch, one sized burger with an
    /// extras choice on the default menu, published by the owner unless
    /// <paramref name="publish"/> is false.</summary>
    private async Task<Scenario> SetupAsync(bool publish = true)
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        var own = Guid.NewGuid();
        var other = Guid.NewGuid();
        _stores.AddBranchWithId(tenantId, store.StoreId, own, "own", "Own Branch");
        _stores.AddBranchWithId(tenantId, store.StoreId, other, "other", "Other Branch", isMain: false);

        var owner = OwnerService();
        var product = (await CatalogSeed.CreateProductAsync(owner,
            new CreateCatalogProductRequest("Chicken Burger", BasePrice: 450m))).Value!;
        var variant = (await owner.CreateVariantAsync(product.Id,
            new CreateCatalogVariantRequest("Large", Price: 650m))).Value!;
        var group = (await owner.CreateModifierGroupAsync(product.Id,
            new CreateCatalogModifierGroupRequest("Extras", false, 0, 2))).Value!;
        var modifier = (await owner.CreateModifierAsync(product.Id, group.Id,
            new CreateCatalogModifierRequest("Extra Cheese", PriceDelta: 80m))).Value!;
        var menu = (await owner.GetDefaultMenuAsync()).Value!;
        var item = (await CatalogSeed.AddItemAsync(owner, menu.Id,
            new CreateCatalogMenuItemRequest(product.Id))).Value!;
        if (publish)
        {
            var published = await owner.PublishMenuAsync(menu.Id);
            Assert.True(published.IsSuccess, published.Failure?.Code);
        }
        return new Scenario(menu.Id, item.Id, product.Id, variant.Id, modifier.Id, own, other);
    }

    private async Task<CatalogPublishedContent> LiveContentAsync(Guid menuId)
    {
        var menu = await _db.Menus.AsNoTracking().SingleAsync(x => x.Id == menuId);
        var snapshot = await _db.PublishedMenus.AsNoTracking()
            .SingleAsync(x => x.Id == menu.PublishedSnapshotId);
        return CatalogPublishedContentSerializer.Deserialize(snapshot.Content)!;
    }

    private static CatalogPublishedItem LiveItem(CatalogPublishedContent content)
        => content.Sections.SelectMany(s => s.Items)
            .Concat(content.UnsectionedItems).Single();

    [Fact]
    public async Task BranchManager_PublishesOwnExceptionChanges_OnLiveMenu()
    {
        var s = await SetupAsync();
        var manager = BranchManagerService(s.OwnBranch);

        // Own-branch Sold + size price + choice price: each save already
        // succeeds branch-scoped; the auto-live republish must too.
        var soldOut = await manager.SetBranchOverrideAsync(
            s.MenuId, s.ItemId, s.OwnBranch, new SetCatalogBranchOverrideRequest(null, IsAvailable: false));
        Assert.True(soldOut.IsSuccess, soldOut.Failure?.Code);
        var sizePrice = await manager.SetBranchVariantPriceAsync(
            s.OwnBranch, s.VariantId, new SetCatalogBranchVariantPriceRequest(600m));
        Assert.True(sizePrice.IsSuccess, sizePrice.Failure?.Code);
        var choicePrice = await manager.SetBranchModifierPriceAsync(
            s.OwnBranch, s.ModifierId, new SetCatalogBranchModifierPriceRequest(60m));
        Assert.True(choicePrice.IsSuccess, choicePrice.Failure?.Code);

        var published = await manager.PublishMenuAsync(s.MenuId);

        Assert.True(published.IsSuccess, published.Failure?.Code);
        Assert.Equal(2, published.Value!.PublishedVersion);
        Assert.False(published.Value.HasUnpublishedChanges);
        var item = LiveItem(await LiveContentAsync(s.MenuId));
        var ownOverride = Assert.Single(item.BranchOverrides);
        Assert.Equal(s.OwnBranch, ownOverride.BranchId);
        Assert.False(ownOverride.IsAvailable);
        var variant = Assert.Single(item.Variants);
        Assert.Equal(600m, Assert.Single(variant.BranchPrices!).Price);
        var choice = Assert.Single(Assert.Single(item.ModifierGroups).Modifiers);
        Assert.Equal(60m, Assert.Single(choice.BranchPriceDeltas!).PriceDelta);
    }

    [Fact]
    public async Task BranchManager_PendingStructureChange_IsRefused()
    {
        var s = await SetupAsync();
        var owner = OwnerService();
        // Owner's unpublished structure edit (rename) is pending.
        var renamed = await owner.UpdateProductAsync(s.ProductId,
            new UpdateCatalogProductRequest("Renamed Burger", null, null, 450m, "PKR"));
        Assert.True(renamed.IsSuccess, renamed.Failure?.Code);

        var manager = BranchManagerService(s.OwnBranch);
        var soldOut = await manager.SetBranchOverrideAsync(
            s.MenuId, s.ItemId, s.OwnBranch, new SetCatalogBranchOverrideRequest(null, IsAvailable: false));
        Assert.True(soldOut.IsSuccess, soldOut.Failure?.Code);

        var published = await manager.PublishMenuAsync(s.MenuId);

        Assert.False(published.IsSuccess);
        Assert.Equal("catalog.forbidden", published.Failure!.Code);
        Assert.Equal(403, published.Failure.HttpStatus);
        // Nothing went live: customers still see the old name, version 1.
        Assert.Equal("Chicken Burger", LiveItem(await LiveContentAsync(s.MenuId)).Name);
        // The tenant owner can still put the whole draft live.
        var ownerPublish = await owner.PublishMenuAsync(s.MenuId);
        Assert.True(ownerPublish.IsSuccess, ownerPublish.Failure?.Code);
        Assert.Equal("Renamed Burger", LiveItem(await LiveContentAsync(s.MenuId)).Name);
    }

    [Fact]
    public async Task BranchManager_OtherBranchPendingException_IsRefused()
    {
        var s = await SetupAsync();
        var owner = OwnerService();
        // Another branch's exception is pending in the draft.
        var otherChange = await owner.SetBranchOverrideAsync(
            s.MenuId, s.ItemId, s.OtherBranch, new SetCatalogBranchOverrideRequest(null, IsAvailable: false));
        Assert.True(otherChange.IsSuccess, otherChange.Failure?.Code);

        var manager = BranchManagerService(s.OwnBranch);
        var soldOut = await manager.SetBranchOverrideAsync(
            s.MenuId, s.ItemId, s.OwnBranch, new SetCatalogBranchOverrideRequest(null, IsAvailable: false));
        Assert.True(soldOut.IsSuccess, soldOut.Failure?.Code);

        var published = await manager.PublishMenuAsync(s.MenuId);

        Assert.False(published.IsSuccess);
        Assert.Equal("catalog.forbidden", published.Failure!.Code);
        Assert.Equal(403, published.Failure.HttpStatus);
        Assert.Empty(LiveItem(await LiveContentAsync(s.MenuId)).BranchOverrides);
    }

    [Fact]
    public async Task BranchManager_UnpublishedMenu_IsRefused()
    {
        var s = await SetupAsync(publish: false);
        var manager = BranchManagerService(s.OwnBranch);
        var soldOut = await manager.SetBranchOverrideAsync(
            s.MenuId, s.ItemId, s.OwnBranch, new SetCatalogBranchOverrideRequest(null, IsAvailable: false));
        Assert.True(soldOut.IsSuccess, soldOut.Failure?.Code);

        var published = await manager.PublishMenuAsync(s.MenuId);

        Assert.False(published.IsSuccess);
        Assert.Equal("catalog.forbidden", published.Failure!.Code);
        Assert.Equal(403, published.Failure.HttpStatus);
        // First publish stays the owner's explicit act.
        var ownerPublish = await OwnerService().PublishMenuAsync(s.MenuId);
        Assert.True(ownerPublish.IsSuccess, ownerPublish.Failure?.Code);
    }

    [Fact]
    public async Task NoManageCaller_Publish_IsRefused()
    {
        var s = await SetupAsync();
        // Cashier shape: catalog.view only, no manage on any branch.
        var cashier = new CatalogService(
            _db, _tenant, new TestHttpContextAccessor(_actor), _time, _stores,
            new FakeCatalogPermissionChecker(false, CatalogPermissionNames.View),
            _tenantStatus, branches: _stores, entitlements: new FakeEntitlementReader(),
            branchGuard: new BranchManageGuard());

        var published = await cashier.PublishMenuAsync(s.MenuId);

        Assert.False(published.IsSuccess);
        Assert.Equal("catalog.forbidden", published.Failure!.Code);
        Assert.Equal(403, published.Failure.HttpStatus);
    }

    [Fact]
    public async Task BranchManager_MenuServingOnlyOtherBranch_IsRefused()
    {
        var s = await SetupAsync(publish: false);
        var owner = OwnerService();
        var assigned = await owner.SetMenuBranchesAsync(
            s.MenuId, new SetCatalogMenuBranchesRequest(new[] { s.OtherBranch }));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Code);
        var ownerPublish = await owner.PublishMenuAsync(s.MenuId);
        Assert.True(ownerPublish.IsSuccess, ownerPublish.Failure?.Code);

        var manager = BranchManagerService(s.OwnBranch);
        var soldOut = await manager.SetBranchOverrideAsync(
            s.MenuId, s.ItemId, s.OwnBranch, new SetCatalogBranchOverrideRequest(null, IsAvailable: false));
        Assert.True(soldOut.IsSuccess, soldOut.Failure?.Code);

        var published = await manager.PublishMenuAsync(s.MenuId);

        Assert.False(published.IsSuccess);
        Assert.Equal("catalog.forbidden", published.Failure!.Code);
        Assert.Equal(403, published.Failure.HttpStatus);
    }

    [Fact]
    public async Task BranchManager_Unpublish_StaysTenantOnly()
    {
        var s = await SetupAsync();
        var manager = BranchManagerService(s.OwnBranch);

        var unpublished = await manager.UnpublishMenuAsync(s.MenuId);

        Assert.False(unpublished.IsSuccess);
        Assert.Equal("catalog.forbidden", unpublished.Failure!.Code);
        Assert.Equal(403, unpublished.Failure.HttpStatus);
        var menu = await _db.Menus.AsNoTracking().SingleAsync(x => x.Id == s.MenuId);
        Assert.NotNull(menu.PublishedSnapshotId);
    }
}
