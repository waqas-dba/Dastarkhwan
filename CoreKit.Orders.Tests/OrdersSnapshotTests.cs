using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Pricing and snapshot integrity (design §9, D-006): the stored order carries
/// the names and prices the Catalog validator returned AT PLACEMENT and never
/// re-reads Catalog afterwards — repricing (or renaming, or deactivating) the
/// catalog later cannot change a historical order's lines or totals.
/// </summary>
public sealed class OrdersSnapshotTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();

    public OrdersSnapshotTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus);

    [Fact]
    public async Task Totals_and_line_prices_are_exactly_the_validators_result()
    {
        var s = Build();
        _validator.UnitPrices[s.BurgerItemId] = 650m;
        _validator.UnitPrices[s.FriesItemId] = 200m;

        var result = await s.Service.CreateStaffOrderAsync(new CreateStaffOrderRequest(
            BranchId: s.BranchId, Channel: OrderChannel.Staff, OrderType: OrderType.Takeaway,
            Lines: new[]
            {
                new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1),
                new OrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 3)
            },
            CustomerName: "Counter", CustomerPhone: "03001112223", IdempotencyKey: "snap-1----------"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var order = result.Value!;
        // 650×1 + 200×3 = 1250 — composed from the validator's lines alone.
        Assert.Equal(1250m, order.Subtotal);
        Assert.Equal(1250m, order.Total);
        Assert.Equal(650m, order.Items.Single(i => i.MenuItemId == s.BurgerItemId).LineTotal);
        Assert.Equal(600m, order.Items.Single(i => i.MenuItemId == s.FriesItemId).LineTotal);
    }

    [Fact]
    public async Task Duplicate_lines_each_snapshot_their_own_modifiers_and_notes()
    {
        var s = Build();

        // Two lines for the SAME item+variant, differing only in modifiers and
        // notes (ORD-17 F-2): each stored line must carry ITS OWN snapshot —
        // matching request lines by (item, variant) would stamp the first
        // line's modifiers/notes onto both.
        var result = await s.Service.CreateStaffOrderAsync(new CreateStaffOrderRequest(
            BranchId: s.BranchId, Channel: OrderChannel.Staff, OrderType: OrderType.Takeaway,
            Lines: new[]
            {
                new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1, "First line note"),
                new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.ColaId }, 1, "Second line note")
            },
            CustomerName: "Counter", CustomerPhone: "03001112223", IdempotencyKey: "dup-lines-1-----"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(2, result.Value!.Items.Count);
        var first = Assert.Single(result.Value.Items, i => i.Notes == "First line note");
        var cheese = Assert.Single(first.Modifiers);
        Assert.Equal(s.CheeseId, cheese.ModifierId);
        Assert.Equal(80m, cheese.PriceDelta);
        var second = Assert.Single(result.Value.Items, i => i.Notes == "Second line note");
        var cola = Assert.Single(second.Modifiers);
        Assert.Equal(s.ColaId, cola.ModifierId);
        Assert.Equal(60m, cola.PriceDelta);
    }

    [Fact]
    public async Task Repricing_the_catalog_after_placement_does_not_change_the_stored_order()
    {
        var s = Build();
        _validator.UnitPrices[s.BurgerItemId] = 500m;
        var placed = await OrdersSeed.CreatePendingAsync(s, "snap-2");
        Assert.Equal(1000m, placed.Total);
        var placedLine = Assert.Single(placed.Items);
        Assert.Equal(500m, placedLine.UnitPrice);
        Assert.False(string.IsNullOrWhiteSpace(placedLine.ProductName));

        // The catalog moves on: the same item now prices at 9999.
        _validator.UnitPrices[s.BurgerItemId] = 9999m;

        var reread = await s.Service.GetOrderAsync(placed.Id);
        Assert.True(reread.IsSuccess, reread.Failure?.Code);
        var line = Assert.Single(reread.Value!.Items);
        Assert.Equal(500m, line.UnitPrice);
        Assert.Equal(1000m, line.LineTotal);
        Assert.Equal(placedLine.ProductName, line.ProductName);
        Assert.Equal(placedLine.VariantName, line.VariantName);
        Assert.Equal(1000m, reread.Value.Subtotal);
        Assert.Equal(1000m, reread.Value.Total);
        Assert.Equal("PKR", reread.Value.Currency);

        // And a NEW order sees the new price — the snapshot is per-order, not a freeze.
        var fresh = await OrdersSeed.CreatePendingAsync(s, "snap-3");
        Assert.Equal(19998m, fresh.Total);
    }
}
