using CoreKit.Delivery.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// D-115 (N-08): the lifecycle table's missing exits. Ready previously had
/// exactly one exit (Completed), so an order that could never be handed
/// over — customer gone, or a delivery that failed permanently — was
/// trapped forever. Ready → Cancelled now exists (reason required, as for
/// every non-early cancel), and a DeliveryFailed fulfillment exits through
/// it. Completed still requires the terminal-for-type fulfillment, so the
/// new exit cannot skip the lifecycle.
/// </summary>
public sealed class OrdersReadyExitTests : IDisposable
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

    public OrdersReadyExitTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus);

    private static async Task<OrderDetailDto> AdvanceAsync(OrdersScenario s, OrderDetailDto order, FulfillmentStatus target)
    {
        var result = await s.Delivery.TransitionAsync(order.Id,
            new DeliveryTransitionRequest((DeliveryStatus)(int)target));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return (await s.Service.GetOrderAsync(order.Id)).Value!;
    }

    [Fact]
    public async Task A_ready_order_can_be_cancelled_with_a_reason()
    {
        var s = Build();
        var ready = await OrdersSeed.CreateReadyAsync(s, "ready-cancel");

        var cancelled = await OrdersSeed.TransitionAsync(s, ready, OrderStatus.Cancelled, reason: "Customer never arrived");

        Assert.Equal(OrderStatus.Cancelled, cancelled.Status);
        var entry = Assert.Single(cancelled.History, h => h.ToStatus == OrderStatus.Cancelled);
        Assert.Equal(OrderStatus.Ready, entry.FromStatus);
        Assert.Equal("Customer never arrived", entry.Reason);
    }

    [Fact]
    public async Task Cancelling_a_ready_order_without_a_reason_fails_and_changes_nothing()
    {
        var s = Build();
        var ready = await OrdersSeed.CreateReadyAsync(s, "ready-cancel-noreason");

        var result = await s.Service.TransitionAsync(ready.Id,
            new OrderTransitionRequest(TargetStatus: OrderStatus.Cancelled,
                ExpectedConcurrencyStamp: ready.ConcurrencyStamp));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        var after = await s.Service.GetOrderAsync(ready.Id);
        Assert.Equal(OrderStatus.Ready, after.Value!.Status);
    }

    [Fact]
    public async Task A_permanently_failed_delivery_exits_through_ready_cancel_and_can_never_complete()
    {
        var s = Build();
        var request = new CreateStaffOrderRequest(
            BranchId: s.BranchId, Channel: OrderChannel.Staff, OrderType: OrderType.Delivery,
            Lines: new[] { new OrderLineRequest(s.FriesItemId, null, Array.Empty<Guid>(), 1) },
            CustomerName: "Delivery Customer", CustomerPhone: "03001234567",
            IdempotencyKey: "ready-delivery-failed",
            DeliveryAddress: "House 1, Street 2, Rawalpindi");
        var created = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(created.IsSuccess, created.Failure?.Code);
        var order = created.Value!;
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Preparing);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Ready);
        order = await AdvanceAsync(s, order, (FulfillmentStatus)(int)DeliveryStatus.Dispatched);
        order = await AdvanceAsync(s, order, (FulfillmentStatus)(int)DeliveryStatus.DeliveryFailed);
        Assert.Equal((FulfillmentStatus)(int)DeliveryStatus.DeliveryFailed, order.FulfillmentStatus);

        // A failed delivery can never complete (terminal-for-type is
        // Delivered, not DeliveryFailed).
        var complete = await s.Service.TransitionAsync(order.Id,
            new OrderTransitionRequest(TargetStatus: OrderStatus.Completed,
                ExpectedConcurrencyStamp: order.ConcurrencyStamp));
        Assert.False(complete.IsSuccess);
        Assert.Equal("orders.invalid_transition", complete.Failure!.Code);

        // The terminal exit for the permanently-failed delivery: void the
        // order from Ready with the reason recorded.
        var cancelled = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Cancelled,
            reason: "Delivery failed permanently: address unreachable");
        Assert.Equal(OrderStatus.Cancelled, cancelled.Status);
        Assert.Equal((FulfillmentStatus)(int)DeliveryStatus.DeliveryFailed, cancelled.FulfillmentStatus);
    }

    [Fact]
    public void The_table_still_forbids_skipping_states()
    {
        // The new exit widens Ready only to Cancelled: no Ready → Preparing
        // back-step, no Pending → Ready skip, and terminal states stay shut.
        Assert.True(CoreKit.Orders.Domain.OrderStatusTransitions.IsAllowed(OrderStatus.Ready, OrderStatus.Cancelled));
        Assert.True(CoreKit.Orders.Domain.OrderStatusTransitions.RequiresReason(OrderStatus.Ready, OrderStatus.Cancelled));
        Assert.False(CoreKit.Orders.Domain.OrderStatusTransitions.IsAllowed(OrderStatus.Ready, OrderStatus.Preparing));
        Assert.False(CoreKit.Orders.Domain.OrderStatusTransitions.IsAllowed(OrderStatus.PendingConfirmation, OrderStatus.Ready));
        Assert.False(CoreKit.Orders.Domain.OrderStatusTransitions.IsAllowed(OrderStatus.Cancelled, OrderStatus.Confirmed));
        Assert.False(CoreKit.Orders.Domain.OrderStatusTransitions.IsAllowed(OrderStatus.Completed, OrderStatus.Cancelled));
    }
}
