using CoreKit.Access.Contracts;
using CoreKit.Catalog.Contracts;
using CoreKit.Identity.Contracts;
using CoreKit.Store.Contracts;
using Dastarkhwan.Integration.Business;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// Business tab unified activity (2027-01-02): owner-only, last
/// 1 month by default, shop+menu merged newest-first with cursor
/// paging, chip counts, and truthful actor enrichment (unknown
/// shop actor stays null, never faked).
/// </summary>
public sealed class BusinessActivityTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly Guid ManagerId = Guid.NewGuid();
    private static readonly Guid BranchId = Guid.NewGuid();
    private static readonly DateTime Now = new(2027, 1, 2, 10, 0, 0, DateTimeKind.Utc);

    private sealed class FakeTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    private sealed class FakeMenuReader : ICatalogMenuActivityReader
    {
        public List<MenuActivityFeedRow> Rows { get; } = new();
        public MenuActivityFeedQuery? LastQuery { get; private set; }

        public Task<MenuActivityFeedPage> QueryMenuActivityAsync(
            MenuActivityFeedQuery query, CancellationToken ct = default)
        {
            LastQuery = query;
            var scoped = Rows
                .Where(r => query.SinceUtc is null || r.OccurredAtUtc >= query.SinceUtc)
                .Where(r => query.BranchId is null || r.BranchId is null || r.BranchId == query.BranchId)
                .ToArray();
            var filtered = scoped
                .Where(r => query.Kind == "all" || r.Category == query.Kind)
                .Where(r => query.CursorOccurredAtUtc is null
                    || r.OccurredAtUtc < query.CursorOccurredAtUtc
                    || (r.OccurredAtUtc == query.CursorOccurredAtUtc
                        && r.Id.CompareTo(query.CursorId!.Value) < 0))
                .OrderByDescending(r => r.OccurredAtUtc).ThenByDescending(r => r.Id)
                .Take(query.Limit).ToArray();
            return Task.FromResult(new MenuActivityFeedPage(filtered,
                scoped.Count(r => r.Category == "menu"),
                scoped.Count(r => r.Category == "price"),
                scoped.Count(r => r.Category == "deleted")));
        }
    }

    private sealed class FakeShopReader : IStoreActivityReader
    {
        public List<StoreActivityFeedRow> Rows { get; } = new();
        public StoreActivityFeedQuery? LastQuery { get; private set; }

        public Task<StoreActivityFeedPage> QueryStoreActivityAsync(
            StoreActivityFeedQuery query, CancellationToken ct = default)
        {
            LastQuery = query;
            var scoped = Rows
                .Where(r => query.SinceUtc is null || r.OccurredAtUtc >= query.SinceUtc)
                .Where(r => query.BranchId is null || r.BranchId is null || r.BranchId == query.BranchId)
                .ToArray();
            var filtered = scoped
                .Where(r => query.Kind == "all" || r.Category == query.Kind)
                .Where(r => query.CursorOccurredAtUtc is null
                    || r.OccurredAtUtc < query.CursorOccurredAtUtc
                    || (r.OccurredAtUtc == query.CursorOccurredAtUtc
                        && r.Id.CompareTo(query.CursorId!.Value) < 0))
                .OrderByDescending(r => r.OccurredAtUtc).ThenByDescending(r => r.Id)
                .Take(query.Limit).ToArray();
            return Task.FromResult(new StoreActivityFeedPage(filtered,
                scoped.Count(r => r.Category == "shop"),
                scoped.Count(r => r.Category == "deleted")));
        }
    }

    private sealed class FakeAccess : IAccessService
    {
        private EffectiveAccess For(Guid userId) => userId == OwnerId
            ? new EffectiveAccess(true, true,
                new HashSet<string> { "store.view" }, new[] { "Owner" })
            : userId == ManagerId
                ? new EffectiveAccess(true, false,
                    new HashSet<string> { "store.view", "catalog.manage" },
                    new[] { "Manager" })
                : EffectiveAccess.None;

        public Task<EffectiveAccess> GetAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default)
            => Task.FromResult(For(userId));
        public Task<EffectiveAccess> GetFreshAccessAsync(Guid userId, AccessScope scope, CancellationToken ct = default)
            => Task.FromResult(For(userId));
        public Task<bool> HasPermissionAsync(Guid userId, AccessScope scope, string permission, CancellationToken ct = default)
            => Task.FromResult(For(userId).Has(permission));
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<AccessResult<EffectiveAccess>> GetMyAccessAsync(CancellationToken ct = default)
            => Task.FromResult(AccessResult.Success(EffectiveAccess.None));
        public Task<IReadOnlyList<Guid>> ListUserIdsWithRoleAsync(AccessScope scope, string roleName, long? membershipGeneration, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>());
        public Task<bool> UserHasRoleAsync(AccessScope scope, Guid userId, string roleName, long? membershipGeneration, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<IReadOnlyList<AccessRoleDto>> ListRolesAsync(AccessScope scope, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AccessRoleDto>>(Array.Empty<AccessRoleDto>());
    }

    private sealed class FakeBranches : IBranchResolver
    {
        private static StoreBranchSummary Main => new(
            BranchId, Guid.NewGuid(), TenantId, "main", "Main Branch",
            StoreBranchStatus.Active, true, "Asia/Karachi");
        public Task<StoreBranchSummary?> GetBranchAsync(Guid tenantId, Guid branchId, CancellationToken ct = default)
            => Task.FromResult<StoreBranchSummary?>(branchId == BranchId ? Main : null);
        public Task<StoreBranchSummary?> GetMainBranchAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<StoreBranchSummary?>(Main);
        public Task<IReadOnlyList<StoreBranchSummary>> ListBranchesAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<StoreBranchSummary>>(new[] { Main });
    }

    private sealed class FakeContacts : IUserContactReader
    {
        public Task<UserContact?> GetContactAsync(Guid userId, CancellationToken ct = default)
            => Task.FromResult<UserContact?>(userId == ManagerId
                ? new UserContact(null, null, "Ali Raza") : null);
    }

    private static MenuActivityFeedRow MenuRow(int minutesAgo, string category = "price") => new(
        Guid.NewGuid(), Now.AddMinutes(-minutesAgo), ManagerId, "Ali Raza", "Manager",
        BranchId, "Main Branch", category, "Price changed — Karahi", null,
        "Rs 800", "Rs 900", true, false, category == "deleted", 1,
        "prices", BranchId, "Karahi");

    private static StoreActivityFeedRow ShopRow(int minutesAgo, Guid? actor = null,
        string category = "shop") => new(
        Guid.NewGuid(), Now.AddMinutes(-minutesAgo), actor ?? ManagerId,
        BranchId, "Main Branch", category, "branch.hours_updated",
        "Branch hours changed", null, true, false, category == "deleted",
        "branches", BranchId, "Main Branch");

    private static (BusinessActivityService Service, FakeMenuReader Menu, FakeShopReader Shop) Build()
    {
        var menu = new FakeMenuReader();
        var shop = new FakeShopReader();
        var service = new BusinessActivityService(
            menu, shop, new FakeAccess(), new FakeBranches(),
            new FakeContacts(), new FakeTime());
        return (service, menu, shop);
    }

    [Fact]
    public async Task Owner_gets_merged_feed_last_month_by_default_with_counts()
    {
        var (service, menu, shop) = Build();
        menu.Rows.Add(MenuRow(10));
        menu.Rows.Add(MenuRow(60 * 24 * 40, "menu")); // older than 1 month
        shop.Rows.Add(ShopRow(5));
        shop.Rows.Add(ShopRow(20, actor: Guid.NewGuid())); // unknown actor

        var result = await service.GetAsync(
            TenantId, OwnerId, null, null, null, null, null, null);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        var page = result.Page!;
        Assert.Equal("30", page.Range);
        Assert.Equal(Now.AddDays(-30), page.SinceUtc);
        Assert.Equal(Now.AddDays(-30), menu.LastQuery!.SinceUtc);
        Assert.Equal(3, page.TotalCount);
        Assert.Equal(new BusinessActivityCountsDto(3, 0, 2, 1, 0), page.Counts);
        Assert.Equal(new[] { "shop", "menu", "shop" },
            page.Items.Select(i => i.Source).ToArray());
        // Known shop actor enriched; unknown stays null, never faked.
        Assert.Equal("Ali Raza", page.Items[0].ActorName);
        Assert.Equal("Manager", page.Items[0].ActorRole);
        Assert.Null(page.Items[2].ActorName);
        Assert.Null(page.Items[2].ActorRole);
        Assert.Null(page.Items[0].OldValue);
        Assert.Equal("branch.hours_updated", page.Items[0].Operation);
        Assert.Null(page.NextCursor);
    }

    [Fact]
    public async Task Manager_is_refused_and_bad_filters_are_plain_400s()
    {
        var (service, _, _) = Build();
        var denied = await service.GetAsync(
            TenantId, ManagerId, null, null, null, null, null, null);
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.HttpStatus);
        Assert.Equal("store.forbidden", denied.ErrorCode);

        var badKind = await service.GetAsync(
            TenantId, OwnerId, null, null, "orders", null, null, null);
        Assert.Equal(400, badKind.HttpStatus);
        var badCursor = await service.GetAsync(
            TenantId, OwnerId, "not-a-cursor!!", null, null, null, null, null);
        Assert.Equal(400, badCursor.HttpStatus);
        var foreignBranch = await service.GetAsync(
            TenantId, OwnerId, null, null, null, Guid.NewGuid(), null, null);
        Assert.Equal(404, foreignBranch.HttpStatus);
    }

    [Fact]
    public async Task Cursor_pages_the_merged_feed_without_overlap()
    {
        var (service, menu, shop) = Build();
        for (var i = 0; i < 15; i++) menu.Rows.Add(MenuRow(i * 2 + 1));
        for (var i = 0; i < 15; i++) shop.Rows.Add(ShopRow(i * 2 + 2));

        var first = (await service.GetAsync(
            TenantId, OwnerId, null, null, null, null, "all", 20)).Page!;
        Assert.Equal(20, first.Items.Count);
        Assert.Equal(30, first.TotalCount);
        Assert.NotNull(first.NextCursor);

        var second = (await service.GetAsync(
            TenantId, OwnerId, first.NextCursor, null, null, null, "all", 20)).Page!;
        Assert.Equal(10, second.Items.Count);
        Assert.Null(second.NextCursor);
        Assert.Empty(first.Items.Select(i => i.Id)
            .Intersect(second.Items.Select(i => i.Id)));
        Assert.True(second.Items[0].OccurredAtUtc <= first.Items[^1].OccurredAtUtc);
    }
}
