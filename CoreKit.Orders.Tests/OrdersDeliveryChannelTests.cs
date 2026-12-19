using CoreKit.Catalog.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// D-115 (N-03): a Delivery order must pass the DELIVERY legs — the
/// ordering.delivery entitlement + branch Delivery channel + open legs
/// composed by Store, and every item's Delivery applicability composed by
/// Catalog — WHATEVER channel the order arrived on. Before the fix a
/// WhatsApp order with OrderType=Delivery checked only the WhatsAppOrdering
/// legs, so delivery orders could be taken by branches that could not
/// deliver. Also pins the N-17 order-size caps at the Orders boundary and
/// the N-07 WalkIn → Takeaway mapping.
/// </summary>
public sealed class OrdersDeliveryChannelTests : IDisposable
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

    public OrdersDeliveryChannelTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus);

    private static CreateStaffOrderRequest DeliveryRequest(OrdersScenario s, string key, OrderChannel channel)
        => new(
            BranchId: s.BranchId,
            Channel: channel,
            OrderType: OrderType.Delivery,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Delivery Customer",
            CustomerPhone: "03001234567",
            IdempotencyKey: OrdersSeed.PadKey(key),
            DeliveryAddress: "House 1, Street 2, Rawalpindi");

    [Fact]
    public async Task WhatsApp_delivery_is_rejected_when_the_branch_delivery_legs_fail()
    {
        var s = Build();
        _availability.IneligibleChannels.Add(BranchChannel.Delivery);

        var result = await s.Service.CreateStaffOrderAsync(DeliveryRequest(s, "wa-del-1", OrderChannel.WhatsApp));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.channel_not_in_plan", result.Failure!.Code);
        // The Delivery legs really were consulted, not just WhatsApp's.
        Assert.Contains(_availability.EligibilityCalls, c => c.Channel == BranchChannel.Delivery);
        Assert.Contains(_availability.EligibilityCalls, c => c.Channel == BranchChannel.WhatsAppOrdering);
    }

    [Fact]
    public async Task WhatsApp_delivery_is_rejected_when_items_are_not_offered_for_delivery()
    {
        var s = Build();
        _validator.FailChannels.Add(CatalogChannel.Delivery);

        var result = await s.Service.CreateStaffOrderAsync(DeliveryRequest(s, "wa-del-2", OrderChannel.WhatsApp));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.channel_not_offered", result.Failure!.Code);
        Assert.Contains(_validator.Requests, r => r.Channel == CatalogChannel.Delivery);
    }

    [Fact]
    public async Task WhatsApp_delivery_is_accepted_when_every_delivery_leg_passes()
    {
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(DeliveryRequest(s, "wa-del-3", OrderChannel.WhatsApp));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(OrderType.Delivery, result.Value!.OrderType);
        Assert.Equal(OrderChannel.WhatsApp, result.Value.Channel);
        Assert.Contains(_availability.EligibilityCalls, c => c.Channel == BranchChannel.Delivery);
        Assert.Contains(_validator.Requests, r => r.Channel == CatalogChannel.Delivery);
    }

    [Fact]
    public async Task Website_delivery_placement_is_rejected_when_the_branch_delivery_legs_fail()
    {
        var s = Build();
        _availability.IneligibleChannels.Add(BranchChannel.Delivery);

        var request = new PublicOrderRequest(
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Guest Customer",
            CustomerPhone: "03007654321",
            OrderType: OrderType.Delivery,
            IdempotencyKey: "web-del-1-------",
            DeliveryAddress: "House 9, Street 4, Rawalpindi", ExpectedTotal: 500m);
        var result = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode, request);

        Assert.False(result.IsSuccess);
        // E-09 public plane: entitlement/configuration legs collapse into
        // the truthful channel_not_eligible code without naming the failed
        // leg or leaking plan state — and the Delivery legs were asked.
        Assert.Equal("orders.channel_not_eligible", result.Failure!.Code);
        Assert.Contains(_availability.EligibilityCalls, c => c.Channel == BranchChannel.Delivery);
    }

    [Fact]
    public async Task A_line_quantity_above_the_cap_is_a_validation_failure_not_a_500()
    {
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "cap-qty", quantity: 1001));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task More_lines_than_the_cap_is_a_validation_failure()
    {
        var s = Build();
        var lines = Enumerable.Range(0, 101)
            .Select(_ => new OrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 1))
            .ToArray();
        var request = new CreateStaffOrderRequest(
            BranchId: s.BranchId, Channel: OrderChannel.Staff, OrderType: OrderType.Takeaway,
            Lines: lines, CustomerName: "Bulk Customer", CustomerPhone: "03001234567",
            IdempotencyKey: "cap-lines-------");

        var result = await s.Service.CreateStaffOrderAsync(request);

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task WalkIn_is_checked_against_the_takeaway_legs()
    {
        // N-07: WalkIn is a counter sale handed to the customer at the
        // branch — the Takeaway fulfilment shape — so its eligibility leg
        // is Takeaway by design (dine-in ordering stays excluded, D-004).
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "walkin-1", orderType: OrderType.WalkIn));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Contains(_availability.EligibilityCalls, c => c.Channel == BranchChannel.Takeaway);
        Assert.Equal(FulfillmentStatus.AwaitingPickup, result.Value!.FulfillmentStatus);
    }
}
