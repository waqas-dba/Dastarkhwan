using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Domain;
using CoreKit.Catalog.Persistence;
using CoreKit.Catalog.Services;
using CoreKit.Catalog.Tests.Support;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Structured menu activity ("Changes today", 2027-01-02) + sold out
/// today only: same-transaction projection, branch scope, unseen
/// excluding own changes, risk flags, grouped bulk, and the
/// today-only expiry composing at read time.
/// </summary>
public sealed class CatalogMenuActivityTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly CatalogDbContext _db;
    private readonly TestTenant _tenant = new();
    // 2027-01-02 10:00 UTC = 15:00 Karachi; tomorrow shop midnight
    // is 2027-01-02 19:00 UTC.
    private readonly TestTime _time = new()
    {
        Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero)
    };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeCatalogTenantStatusChecker _tenantStatus = new();

    public CatalogMenuActivityTests()
    {
        _connection.Open();
        _db = new CatalogDbContext(_testDb.Builder<CatalogDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private CatalogService Service(
        ICatalogPermissionChecker? checker = null, Guid? actor = null,
        IBranchAccessGuard? branchGuard = null)
        => new(_db, _tenant, new TestHttpContextAccessor(actor ?? _actor), _time,
            _stores, checker ?? new FakeCatalogPermissionChecker(allowAll: true),
            _tenantStatus, branches: _stores,
            entitlements: new FakeEntitlementReader(), branchGuard: branchGuard);

    private async Task<(Guid TenantId, Guid StoreId, StoreBranchSummary Main,
        StoreBranchSummary Second, CatalogMenuItemDto Item)> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var store = _stores.AddStore(tenantId);
        var main = _stores.AddBranch(tenantId, store.StoreId, "main", "Main Branch");
        var second = _stores.AddBranch(tenantId, store.StoreId, "thori", "Thori", isMain: false);
        var service = Service();
        var product = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Chicken Karahi", BasePrice: 800m))).Value!;
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var item = (await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(product.Id))).Value!;
        return (tenantId, store.StoreId, main, second, item);
    }

    [Fact]
    public async Task Branch_price_jump_is_a_risk_event_and_unseen_excludes_own()
    {
        var (_, _, _, second, item) = await SetupAsync();
        var service = Service();
        var set = await service.SetBranchOverrideAsync(item.MenuId, item.Id, second.BranchId,
            new SetCatalogBranchOverrideRequest(1300m));
        Assert.True(set.IsSuccess, set.Failure?.Message);

        var today = await service.GetMenuActivityTodayAsync();
        Assert.True(today.IsSuccess, today.Failure?.Message);
        var row = today.Value!.Items.First(x => x.Category == "prices");
        Assert.Equal(second.BranchId, row.BranchId);
        Assert.Equal("Thori", row.BranchName);
        Assert.Contains("Chicken Karahi", row.Title);
        Assert.Equal("Rs 1,300", row.NewValue);
        Assert.True(row.Risk); // 800 -> 1300 is >50%
        Assert.True(row.IsLive);
        Assert.Equal("prices", row.TargetKind);
        Assert.Equal(second.BranchId, row.TargetBranchId);
        Assert.True(row.IsMine);
        Assert.True(row.IsSeen);
        Assert.Equal(0, today.Value.UnseenCount); // own changes never count
        Assert.True(today.Value.CheckCount >= 1);

        // Another manager sees it as unseen until they mark seen.
        var other = Service(actor: Guid.NewGuid());
        var otherToday = await other.GetMenuActivityTodayAsync();
        Assert.True(otherToday.Value!.UnseenCount >= 1);
        Assert.Contains(otherToday.Value.Items, x => x.Id == row.Id && !x.IsSeen && !x.IsMine);
        Assert.True((await other.MarkMenuActivitySeenAsync()).Value);
        var after = await other.GetMenuActivityTodayAsync();
        Assert.Equal(0, after.Value!.UnseenCount);
    }

    [Fact]
    public async Task Price_and_sold_out_in_one_save_stage_two_events()
    {
        var (_, _, _, second, item) = await SetupAsync();
        var service = Service();
        var set = await service.SetBranchOverrideAsync(item.MenuId, item.Id, second.BranchId,
            new SetCatalogBranchOverrideRequest(900m, IsAvailable: false,
                SoldOutMode: CatalogSoldOutModes.Today));
        Assert.True(set.IsSuccess, set.Failure?.Message);
        Assert.Equal(new DateTime(2027, 1, 2, 19, 0, 0, DateTimeKind.Utc),
            set.Value!.SoldOutUntilUtc);

        var feed = await service.ListMenuActivityAsync(null, "Chicken Karahi", null);
        Assert.Contains(feed.Value!.Items,
            x => x.Category == "prices" && x.BranchId == second.BranchId);
        Assert.Contains(feed.Value.Items,
            x => x.Category == "sold" && x.BranchId == second.BranchId
                 && x.NewValue == "Sold out today");
    }

    [Fact]
    public async Task Branch_manager_sees_assigned_plus_shared_only_and_view_only_gets_no_feed()
    {
        var (_, _, main, second, item) = await SetupAsync();
        var service = Service();
        await service.SetBranchOverrideAsync(item.MenuId, item.Id, main.BranchId,
            new SetCatalogBranchOverrideRequest(850m));
        await service.SetBranchOverrideAsync(item.MenuId, item.Id, second.BranchId,
            new SetCatalogBranchOverrideRequest(900m));

        var guard = new AssignedGuard(second.BranchId);
        var manager = Service(
            new FakeCatalogPermissionChecker(false, CatalogPermissionNames.Manage),
            actor: Guid.NewGuid(), branchGuard: guard);
        var feed = await manager.ListMenuActivityAsync(null, null, null);
        Assert.True(feed.IsSuccess, feed.Failure?.Message);
        Assert.Contains(feed.Value!.Items, x => x.BranchId == second.BranchId);
        Assert.Contains(feed.Value.Items, x => x.BranchId == null); // shared food added
        Assert.DoesNotContain(feed.Value.Items, x => x.BranchId == main.BranchId);

        var cashier = Service(
            new FakeCatalogPermissionChecker(false, CatalogPermissionNames.View),
            actor: Guid.NewGuid());
        var denied = await cashier.GetMenuActivityTodayAsync();
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.Failure!.HttpStatus);
    }

    private sealed class AssignedGuard(Guid branchId) : IBranchAccessGuard
    {
        public Task<bool> HasPermissionForBranchAsync(Guid id, string permission,
            bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(id == branchId);
        public Task<bool> HasTenantPermissionAsync(string permission,
            bool fresh = false, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<IReadOnlyList<Guid>?> AuthorizedBranchIdsAsync(
            string permission, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>?>(new[] { branchId });
    }

    [Fact]
    public async Task Bulk_prices_group_into_one_row_and_delete_snapshots_the_name()
    {
        var (_, _, _, second, item) = await SetupAsync();
        var service = Service();
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var product2 = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Naan", BasePrice: 50m))).Value!;
        var item2 = (await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(product2.Id))).Value!;

        var bulk = await service.BulkAdjustPricesAsync(new BulkPriceRequest(
            menu.Id, new[] { item.Id, item2.Id },
            BulkPriceTarget.BranchOverridePrice, BulkPriceMode.SetFixed, 0m, second.BranchId));
        Assert.True(bulk.IsSuccess, bulk.Failure?.Message);

        var prices = await service.ListMenuActivityAsync(null, null, "prices");
        var grouped = prices.Value!.Items.Where(x => x.BatchCount == 2).ToArray();
        Assert.Single(grouped);
        Assert.True(grouped[0].Risk); // Rs 0 in the batch
        Assert.Equal(second.BranchId, grouped[0].BranchId);

        var deleted = await service.DeleteProductAsync(product2.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Message);
        var check = await service.ListMenuActivityAsync(null, "Naan", "check");
        Assert.Contains(check.Value!.Items,
            x => x.Title.Contains("Naan") && x.Risk);
    }

    [Fact]
    public async Task Sold_out_today_stamps_tomorrow_shop_midnight_and_clears_when_back_on()
    {
        var (_, _, _, _, item) = await SetupAsync();
        var service = Service();
        var updated = await service.UpdateMenuItemAsync(item.MenuId, item.Id,
            new UpdateCatalogMenuItemRequest(item.SectionId, item.Price, item.Description,
                item.DisplayOrder, IsAvailable: false,
                item.DineIn, item.Takeaway, item.WhatsAppOrdering, item.Delivery,
                SoldOutMode: CatalogSoldOutModes.Today));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        Assert.Equal(new DateTime(2027, 1, 2, 19, 0, 0, DateTimeKind.Utc),
            updated.Value!.SoldOutUntilUtc);

        var feed = await service.ListMenuActivityAsync(null, null, "sold");
        // Overall sold-out is a DRAFT placement leg: not live until
        // the next publish (branch sold-here is the auto-live leg).
        Assert.Contains(feed.Value!.Items,
            x => x.Title.Contains("sold out today") && !x.IsLive);

        var back = await service.UpdateMenuItemAsync(item.MenuId, item.Id,
            new UpdateCatalogMenuItemRequest(item.SectionId, item.Price, item.Description,
                item.DisplayOrder, IsAvailable: true,
                item.DineIn, item.Takeaway, item.WhatsAppOrdering, item.Delivery));
        Assert.True(back.IsSuccess, back.Failure?.Message);
        Assert.Null(back.Value!.SoldOutUntilUtc);

        var bad = await service.UpdateMenuItemAsync(item.MenuId, item.Id,
            new UpdateCatalogMenuItemRequest(item.SectionId, item.Price, item.Description,
                item.DisplayOrder, IsAvailable: false,
                item.DineIn, item.Takeaway, item.WhatsAppOrdering, item.Delivery,
                SoldOutMode: "week"));
        Assert.False(bad.IsSuccess);
        Assert.Equal("catalog.validation", bad.Failure!.Code);
    }

    [Fact]
    public async Task Bulk_sold_out_activity_live_leg_matches_the_target()
    {
        var (_, _, _, second, item) = await SetupAsync();
        var service = Service();

        // Overall bulk: draft placements, so the grouped event must
        // NOT claim customers see it now.
        var overall = await service.BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            item.MenuId, new[] { item.Id }, BulkAvailabilityTarget.Overall,
            IsAvailable: false, SoldOutMode: CatalogSoldOutModes.Today));
        Assert.True(overall.IsSuccess, overall.Failure?.Message);
        var feed = await service.ListMenuActivityAsync(null, null, "sold");
        var overallRow = feed.Value!.Items.Single(
            x => x.Title.Contains("sold out today") && x.BranchId == null);
        Assert.False(overallRow.IsLive);

        // Branch-override bulk: the auto-live exception leg, so the
        // grouped event IS live and carries the branch.
        var branch = await service.BulkSetAvailabilityAsync(new BulkAvailabilityRequest(
            item.MenuId, new[] { item.Id }, BulkAvailabilityTarget.BranchOverride,
            IsAvailable: false, BranchId: second.BranchId,
            SoldOutMode: CatalogSoldOutModes.Today));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        feed = await service.ListMenuActivityAsync(null, null, "sold");
        var branchRow = feed.Value!.Items.Single(x => x.BranchId == second.BranchId);
        Assert.True(branchRow.IsLive);
    }

    [Fact]
    public void Sold_out_expiry_composes_at_read_time()
    {
        var until = new DateTime(2027, 1, 2, 19, 0, 0, DateTimeKind.Utc);
        Assert.False(CatalogSoldOut.Effective(false, until, until.AddMinutes(-1)));
        Assert.True(CatalogSoldOut.Effective(false, until, until));
        Assert.False(CatalogSoldOut.Effective(false, null, until.AddDays(30)));
        Assert.True(CatalogSoldOut.Effective(true, null, until));
    }

    [Fact]
    public async Task Business_feed_reader_counts_kinds_and_deleted_is_structured()
    {
        var (tenantId, _, _, second, item) = await SetupAsync();
        var service = Service();
        await service.SetBranchOverrideAsync(item.MenuId, item.Id, second.BranchId,
            new SetCatalogBranchOverrideRequest(900m));
        var menu = (await service.GetDefaultMenuAsync()).Value!;
        var product2 = (await CatalogSeed.CreateProductAsync(service,
            new CreateCatalogProductRequest("Naan", BasePrice: 50m))).Value!;
        await CatalogSeed.AddItemAsync(service, menu.Id,
            new CreateCatalogMenuItemRequest(product2.Id));
        await service.DeleteProductAsync(product2.Id);

        var reader = new CatalogMenuActivityReader(_db);
        var all = await reader.QueryMenuActivityAsync(new MenuActivityFeedQuery(
            tenantId, null, null, null, "all", null, null, 50));
        Assert.True(all.PriceCount >= 1);
        Assert.True(all.DeletedCount >= 1);
        Assert.Contains(all.Rows, r => r.Category == "deleted" && r.IsDeleted
            && r.Title.Contains("Naan"));

        var deleted = await reader.QueryMenuActivityAsync(new MenuActivityFeedQuery(
            tenantId, null, null, null, "deleted", null, null, 50));
        Assert.All(deleted.Rows, r => Assert.True(r.IsDeleted));
        Assert.Contains(deleted.Rows, r => r.Title.Contains("Food deleted: Naan"));

        // Branch narrowing keeps shared rows (the delete) plus that branch.
        var narrowed = await reader.QueryMenuActivityAsync(new MenuActivityFeedQuery(
            tenantId, null, second.BranchId, null, "all", null, null, 50));
        Assert.Contains(narrowed.Rows, r => r.BranchId == second.BranchId);
        Assert.Contains(narrowed.Rows, r => r.BranchId == null && r.IsDeleted);
    }

    [Fact]
    public async Task Drawer_cursor_pages_newest_first()
    {
        var (_, _, _, second, item) = await SetupAsync();
        var service = Service();
        for (var i = 0; i < 35; i++)
            await service.SetBranchOverrideAsync(item.MenuId, item.Id, second.BranchId,
                new SetCatalogBranchOverrideRequest(800m + i));

        var first = await service.ListMenuActivityAsync(null, null, "prices");
        Assert.Equal(30, first.Value!.Items.Count);
        Assert.NotNull(first.Value.NextCursor);
        var secondPage = await service.ListMenuActivityAsync(
            first.Value.NextCursor, null, "prices");
        Assert.True(secondPage.Value!.Items.Count >= 5);
        var ids = first.Value.Items.Select(x => x.Id)
            .Intersect(secondPage.Value.Items.Select(x => x.Id));
        Assert.Empty(ids);
    }
}
