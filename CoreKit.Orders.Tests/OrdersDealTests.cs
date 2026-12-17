using CoreKit.Catalog.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Deal lines on orders (2026-12-15): the validated line's frozen
/// composition snapshots onto the order line (ORD_OrderItemDealComponents)
/// and reaches the staff detail and the kitchen queue, so the kitchen
/// knows what is inside the bundle. The deal price is the validator's
/// unit price — components carry no price of their own. COMPILE-VERIFIED
/// ONLY in the authoring sandbox — first executed verdict is CI.
/// </summary>
public sealed class OrdersDealTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();

    public OrdersDealTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task DealLine_ComponentsSnapshotOntoOrderAndKitchen()
    {
        var s = OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, _permissions, _tenantStatus);
        // The scenario's fries item stands in for the published deal
        // placement; the validator prices it as a deal and carries the
        // frozen composition, exactly the real Catalog validator's payload.
        _menuReader.AddItem(s.FriesItemId, "Family Deal");
        _validator.UnitPrices[s.FriesItemId] = 810m;
        _validator.DealComponents[s.FriesItemId] = new[]
        {
            new CatalogDealComponentSnapshotDto("Family Burger", 2),
            new CatalogDealComponentSnapshotDto("Family Drink", 2),
        };

        var result = await s.Service.CreateStaffOrderAsync(new CreateStaffOrderRequest(
            BranchId: s.BranchId, Channel: OrderChannel.Staff, OrderType: OrderType.Takeaway,
            Lines: new[]
            {
                new OrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 2)
            },
            CustomerName: "Counter", CustomerPhone: "03001112223", IdempotencyKey: "deal-1----------"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var order = result.Value!;
        Assert.Equal(1620m, order.Subtotal);
        var line = Assert.Single(order.Items);
        Assert.Equal("Family Deal", line.ProductName);
        Assert.True(line.IsDeal);
        Assert.Equal(810m, line.UnitPrice);
        Assert.Equal(2, line.DealComponents!.Count);
        Assert.Contains(line.DealComponents,
            c => c.ComponentName == "Family Burger" && c.Quantity == 2);
        Assert.Contains(line.DealComponents,
            c => c.ComponentName == "Family Drink" && c.Quantity == 2);

        // Persisted, not just projected: a fresh detail read carries them.
        var detail = await s.Service.GetOrderAsync(order.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        var detailLine = Assert.Single(detail.Value!.Items);
        Assert.True(detailLine.IsDeal);
        Assert.Equal(2, detailLine.DealComponents!.Count);

        // The kitchen queue shows the composition once confirmed.
        var confirmed = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed);
        Assert.True(confirmed.Items.Single().IsDeal);
        var kitchen = await s.Service.GetKitchenQueueAsync(s.BranchId);
        Assert.True(kitchen.IsSuccess, kitchen.Failure?.Code);
        var kitchenOrder = Assert.Single(kitchen.Value!.Orders);
        var kitchenLine = Assert.Single(kitchenOrder.Items);
        Assert.True(kitchenLine.IsDeal);
        Assert.Contains(kitchenLine.DealComponents!,
            c => c.ComponentName == "Family Burger" && c.Quantity == 2);
    }

    [Fact]
    public async Task StandardLine_CarriesNoDealComponents()
    {
        var s = OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, _permissions, _tenantStatus);
        var order = await OrdersSeed.CreatePendingAsync(s, "deal-standard-1");
        var line = Assert.Single(order.Items);
        Assert.False(line.IsDeal);
        Assert.Empty(line.DealComponents!);
    }
}
