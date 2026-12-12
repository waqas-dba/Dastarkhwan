using CoreKit.Delivery.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Fulfillment audit (D-124, B-05): every AdvanceFulfillmentAsync move
/// writes an append-only history row in the SAME save as the move — in the
/// one ORD_OrderStatusHistory stream, marked Kind = Fulfillment and
/// interleaved by time with the status entries — carrying the actor, the
/// timestamp and, for a failed delivery, the reason. The order detail
/// projects the entries plus the dispatch/delivery timestamps derived
/// from them. Before B-05 fulfillment was state-only: no actor, no
/// timestamp, no proof anywhere. Same harness shape as
/// OrdersMoneyCompositionTests.
/// </summary>
public sealed class OrdersFulfillmentHistoryTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();

    public OrdersFulfillmentHistoryTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings);

    private async Task<OrderDetailDto> CreateReadyDeliveryAsync(OrdersScenario s, string key)
    {
        var request = OrdersSeed.StaffRequest(s, key, orderType: OrderType.Delivery) with
        { DeliveryAddress = "House 1, Street 2" };
        var placed = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var order = placed.Value!;
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Preparing);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Ready);
        return order;
    }

    private async Task<OrderDetailDto> AdvanceAsync(OrdersScenario s, OrderDetailDto order,
        FulfillmentStatus target, string? reason = null)
    {
        // Pickup handover stays in Orders; delivery moves go through the
        // Delivery module and merge back into the detail timeline.
        if (target == FulfillmentStatus.HandedOver)
        {
            var pickup = await s.Service.AdvanceFulfillmentAsync(order.Id,
                new AdvanceFulfillmentRequest(target, order.ConcurrencyStamp, reason));
            Assert.True(pickup.IsSuccess, pickup.Failure?.Code);
            return pickup.Value!;
        }
        var result = await s.Delivery.TransitionAsync(order.Id,
            new DeliveryTransitionRequest((DeliveryStatus)(int)target, reason));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return (await s.Service.GetOrderAsync(order.Id)).Value!;
    }

    [Fact]
    public async Task Dispatch_then_delivered_produces_two_audited_entries_with_actor_and_timestamps()
    {
        var s = Build();
        var ready = await CreateReadyDeliveryAsync(s, "fh-1");
        Assert.Null(ready.DispatchedAtUtc);
        Assert.Null(ready.DeliveredAtUtc);
        // Every history entry so far is a status entry.
        Assert.All(ready.History, h => Assert.Equal(OrderHistoryKind.Status, h.Kind));

        _time.Now = _time.Now.AddMinutes(5);
        var dispatchedAt = _time.Now.UtcDateTime;
        var dispatched = await AdvanceAsync(s, ready, (FulfillmentStatus)(int)DeliveryStatus.Dispatched);
        Assert.Equal(dispatchedAt, dispatched.DispatchedAtUtc);
        Assert.Null(dispatched.DeliveredAtUtc);

        _time.Now = _time.Now.AddMinutes(20);
        var deliveredAt = _time.Now.UtcDateTime;
        var delivered = await AdvanceAsync(s, dispatched, (FulfillmentStatus)(int)DeliveryStatus.Delivered);
        Assert.Equal(dispatchedAt, delivered.DispatchedAtUtc);
        Assert.Equal(deliveredAt, delivered.DeliveredAtUtc);

        // The one interleaved stream: exactly two fulfillment entries, in
        // time order after the status entries, each with actor + move.
        var fulfillment = delivered.History
            .Where(h => h.Kind == OrderHistoryKind.Fulfillment).ToArray();
        Assert.Equal(2, fulfillment.Length);
        Assert.Equal((FulfillmentStatus)(int)DeliveryStatus.AwaitingDispatch, fulfillment[0].FromFulfillmentStatus);
        Assert.Equal((FulfillmentStatus)(int)DeliveryStatus.Dispatched, fulfillment[0].ToFulfillmentStatus);
        Assert.Equal(dispatchedAt, fulfillment[0].CreatedAtUtc);
        Assert.Equal((FulfillmentStatus)(int)DeliveryStatus.Dispatched, fulfillment[1].FromFulfillmentStatus);
        Assert.Equal((FulfillmentStatus)(int)DeliveryStatus.Delivered, fulfillment[1].ToFulfillmentStatus);
        Assert.Equal(deliveredAt, fulfillment[1].CreatedAtUtc);
        Assert.All(fulfillment, h => Assert.Equal(_actor, h.ActorUserId));
        Assert.All(fulfillment, h => Assert.Equal(OrderActorKind.Staff, h.ActorKind));
        // Interleaving: the last two entries of the whole stream are the
        // fulfillment entries (they happened last).
        Assert.Equal(fulfillment.Select(h => h.Id),
            delivered.History.TakeLast(2).Select(h => h.Id));

        // M5: after completion the merged delivery entries still carry
        // the recorded Ready/Ready order status, not Completed.
        delivered = await OrdersSeed.CollectCodAsync(s, delivered); // D-149 COD before completion
        var completed = await OrdersSeed.TransitionAsync(s, delivered, OrderStatus.Completed);
        Assert.All(completed.History.Where(h => h.Kind == OrderHistoryKind.Fulfillment),
            h => Assert.Equal((OrderStatus.Ready, OrderStatus.Ready), (h.FromStatus, h.ToStatus)));
    }

    [Fact]
    public async Task A_failed_delivery_entry_carries_the_reason_and_a_retry_redispatches()
    {
        var s = Build();
        var ready = await CreateReadyDeliveryAsync(s, "fh-2");
        var dispatched = await AdvanceAsync(s, ready, (FulfillmentStatus)(int)DeliveryStatus.Dispatched);

        _time.Now = _time.Now.AddMinutes(15);
        var failed = await AdvanceAsync(s, dispatched, (FulfillmentStatus)(int)DeliveryStatus.DeliveryFailed,
            "Customer unavailable at the gate");
        var entry = Assert.Single(failed.History,
            h => h.Kind == OrderHistoryKind.Fulfillment
                && h.ToFulfillmentStatus == (FulfillmentStatus)(int)DeliveryStatus.DeliveryFailed);
        Assert.Equal((FulfillmentStatus)(int)DeliveryStatus.Dispatched, entry.FromFulfillmentStatus);
        Assert.Equal("Customer unavailable at the gate", entry.Reason);
        Assert.Equal(_actor, entry.ActorUserId);
        // A failed delivery is neither a dispatch out nor a delivery.
        Assert.Equal(failed.DispatchedAtUtc, dispatched.DispatchedAtUtc);
        Assert.Null(failed.DeliveredAtUtc);

        // The retry (DeliveryFailed → Dispatched) is audited too, and the
        // projected dispatch timestamp moves to the retry's time.
        _time.Now = _time.Now.AddMinutes(30);
        var retried = await AdvanceAsync(s, failed, (FulfillmentStatus)(int)DeliveryStatus.Dispatched);
        Assert.Equal(_time.Now.UtcDateTime, retried.DispatchedAtUtc);
        Assert.Equal(3, retried.History.Count(h => h.Kind == OrderHistoryKind.Fulfillment));
    }

    [Fact]
    public async Task A_takeaway_handover_is_audited_as_a_fulfillment_entry()
    {
        var s = Build();
        var ready = await OrdersSeed.CreateReadyAsync(s, "fh-3");
        var handed = await AdvanceAsync(s, ready, FulfillmentStatus.HandedOver);

        var entry = Assert.Single(handed.History, h => h.Kind == OrderHistoryKind.Fulfillment);
        Assert.Equal(FulfillmentStatus.AwaitingPickup, entry.FromFulfillmentStatus);
        Assert.Equal(FulfillmentStatus.HandedOver, entry.ToFulfillmentStatus);
        Assert.Equal(_actor, entry.ActorUserId);
        Assert.Null(handed.DispatchedAtUtc);
        Assert.Null(handed.DeliveredAtUtc);
    }

    [Fact]
    public async Task An_over_long_fulfillment_reason_is_a_validation_failure_and_writes_nothing()
    {
        var s = Build();
        var ready = await CreateReadyDeliveryAsync(s, "fh-4");
        var dispatched = await AdvanceAsync(s, ready, (FulfillmentStatus)(int)DeliveryStatus.Dispatched);
        var before = dispatched.History.Count;

        var result = await s.Delivery.TransitionAsync(dispatched.Id,
            new DeliveryTransitionRequest(DeliveryStatus.DeliveryFailed, new string('x', 501)));
        Assert.False(result.IsSuccess);
        Assert.Equal("delivery.validation", result.Failure!.Code);

        var reread = await s.Service.GetOrderAsync(dispatched.Id);
        Assert.Equal(before, reread.Value!.History.Count);
        Assert.Equal((FulfillmentStatus)(int)DeliveryStatus.Dispatched, reread.Value.FulfillmentStatus);
    }
}
