using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>Incremental polling feed: seed cursor replays nothing, a new
/// order appears exactly once after the cursor, a transition reappears,
/// and the cursor then goes quiet. Branch filter scopes the feed.</summary>
public sealed class OrdersChangesFeedTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();

    public OrdersChangesFeedTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings);

    [Fact]
    public async Task Seed_cursor_replays_nothing_then_new_and_changed_orders_appear_once()
    {
        var s = Build();
        var existing = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "feed-0"));
        Assert.True(existing.IsSuccess, existing.Failure?.Code);

        var seed = await s.Service.GetOrderChangesAsync(null);
        Assert.True(seed.IsSuccess, seed.Failure?.Code);
        Assert.Empty(seed.Value!.Items);
        Assert.NotNull(seed.Value.NextCursor);

        _time.Now = _time.Now.AddSeconds(30);
        var created = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "feed-1"));
        Assert.True(created.IsSuccess, created.Failure?.Code);

        var first = await s.Service.GetOrderChangesAsync(seed.Value.NextCursor);
        Assert.True(first.IsSuccess, first.Failure?.Code);
        var item = Assert.Single(first.Value!.Items);
        Assert.Equal(created.Value!.Id, item.Id);
        Assert.NotNull(item.ConcurrencyStamp);

        var quiet = await s.Service.GetOrderChangesAsync(first.Value.NextCursor);
        Assert.Empty(quiet.Value!.Items);

        _time.Now = _time.Now.AddSeconds(30);
        var moved = await s.Service.TransitionAsync(created.Value.Id,
            new OrderTransitionRequest(OrderStatus.Confirmed, ExpectedConcurrencyStamp: created.Value.ConcurrencyStamp));
        Assert.True(moved.IsSuccess, moved.Failure?.Code);

        var second = await s.Service.GetOrderChangesAsync(first.Value.NextCursor);
        var changed = Assert.Single(second.Value!.Items);
        Assert.Equal(OrderStatus.Confirmed, changed.Status);
        Assert.NotNull(changed.UpdatedAtUtc);
    }

    [Fact]
    public async Task Branch_filter_scopes_the_feed_and_bad_cursor_seeds()
    {
        var s = Build();
        var seed = await s.Service.GetOrderChangesAsync("not-a-cursor");
        Assert.True(seed.IsSuccess, seed.Failure?.Code);
        Assert.Empty(seed.Value!.Items);

        _time.Now = _time.Now.AddSeconds(30);
        var created = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "feed-2"));
        Assert.True(created.IsSuccess, created.Failure?.Code);

        var otherBranch = await s.Service.GetOrderChangesAsync(seed.Value.NextCursor, Guid.NewGuid());
        Assert.Empty(otherBranch.Value!.Items);

        var ownBranch = await s.Service.GetOrderChangesAsync(seed.Value.NextCursor, created.Value!.BranchId);
        Assert.Single(ownBranch.Value!.Items);
    }
}
