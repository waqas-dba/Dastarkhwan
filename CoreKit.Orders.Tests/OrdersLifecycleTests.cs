using CoreKit.Delivery.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// The §8 state machine: every permitted transition succeeds and writes a
/// history row in the same step; forbidden transitions fail with
/// orders.invalid_transition and change nothing; reject/cancel carry their
/// reason rules; a stale ConcurrencyStamp loses with
/// orders.concurrency_conflict; Completed is blocked until fulfillment is
/// terminal for the order type. States are reached by driving the real
/// transition surface (OrdersSeed drivers), never by seeding rows.
/// </summary>
public sealed class OrdersLifecycleTests : IDisposable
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

    public OrdersLifecycleTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus);

    private async Task<OrdersResult<OrderDetailDto>> TryTransition(OrdersScenario s, OrderDetailDto order,
        OrderStatus target, string? reason = null)
        => await s.Service.TransitionAsync(order.Id,
            new OrderTransitionRequest(TargetStatus: target, Reason: reason, ExpectedConcurrencyStamp: order.ConcurrencyStamp));

    private static void AssertHistoryContains(OrderDetailDto order, OrderStatus from, OrderStatus to)
        => Assert.Contains(order.History, h => h.FromStatus == from && h.ToStatus == to);

    // -- The permitted table (§8) -------------------------------------------

    [Fact]
    public async Task The_full_happy_path_walks_the_table_and_writes_history_for_every_step()
    {
        var s = Build();

        var order = await OrdersSeed.CreatePendingAsync(s, "life-1");
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Preparing);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Ready);
        var handedOver = await s.Service.AdvanceFulfillmentAsync(order.Id,
            new AdvanceFulfillmentRequest(TargetStatus: FulfillmentStatus.HandedOver, ExpectedConcurrencyStamp: order.ConcurrencyStamp));
        Assert.True(handedOver.IsSuccess, handedOver.Failure?.Code);
        order = await OrdersSeed.TransitionAsync(s, handedOver.Value!, OrderStatus.Completed);

        Assert.Equal(OrderStatus.Completed, order.Status);
        Assert.Equal(FulfillmentStatus.HandedOver, order.FulfillmentStatus);
        AssertHistoryContains(order, OrderStatus.PendingConfirmation, OrderStatus.Confirmed);
        AssertHistoryContains(order, OrderStatus.Confirmed, OrderStatus.Preparing);
        AssertHistoryContains(order, OrderStatus.Preparing, OrderStatus.Ready);
        AssertHistoryContains(order, OrderStatus.Ready, OrderStatus.Completed);
        // One history row per transition, stamped with the acting user.
        Assert.True(order.History.Count >= 4);
        Assert.All(order.History, h => Assert.Equal(_actor, h.ActorUserId));
    }

    [Fact]
    public async Task Pending_can_be_rejected_with_a_reason_and_the_reason_is_recorded()
    {
        var s = Build();
        var pending = await OrdersSeed.CreatePendingAsync(s, "life-reject");

        var rejected = await OrdersSeed.TransitionAsync(s, pending, OrderStatus.Rejected, reason: "Out of stock");

        Assert.Equal(OrderStatus.Rejected, rejected.Status);
        var entry = Assert.Single(rejected.History, h => h.ToStatus == OrderStatus.Rejected);
        Assert.Equal("Out of stock", entry.Reason);
    }

    [Fact]
    public async Task Pending_and_confirmed_can_be_cancelled()
    {
        var s = Build();

        var pending = await OrdersSeed.CreatePendingAsync(s, "life-cancel-1");
        var cancelledPending = await OrdersSeed.TransitionAsync(s, pending, OrderStatus.Cancelled);
        Assert.Equal(OrderStatus.Cancelled, cancelledPending.Status);

        var confirmed = await OrdersSeed.CreateConfirmedAsync(s, "life-cancel-2");
        var cancelledConfirmed = await OrdersSeed.TransitionAsync(s, confirmed, OrderStatus.Cancelled, reason: "Customer changed mind");
        Assert.Equal(OrderStatus.Cancelled, cancelledConfirmed.Status);
        AssertHistoryContains(cancelledConfirmed, OrderStatus.Confirmed, OrderStatus.Cancelled);
    }

    // -- Reason rules (§8) ----------------------------------------------------

    [Fact]
    public async Task Reject_without_a_reason_fails_and_changes_nothing()
    {
        var s = Build();
        var pending = await OrdersSeed.CreatePendingAsync(s, "life-reject-noreason");

        var result = await TryTransition(s, pending, OrderStatus.Rejected);

        Assert.False(result.IsSuccess);
        var after = await s.Service.GetOrderAsync(pending.Id);
        Assert.Equal(OrderStatus.PendingConfirmation, after.Value!.Status);
    }

    [Fact]
    public async Task Cancel_from_confirmed_without_a_reason_fails()
    {
        var s = Build();
        var confirmed = await OrdersSeed.CreateConfirmedAsync(s, "life-cancel-noreason");

        var result = await TryTransition(s, confirmed, OrderStatus.Cancelled);

        Assert.False(result.IsSuccess);
        var after = await s.Service.GetOrderAsync(confirmed.Id);
        Assert.Equal(OrderStatus.Confirmed, after.Value!.Status);
    }

    [Fact]
    public async Task Cancel_from_preparing_requires_a_reason_then_succeeds_with_one()
    {
        var s = Build();
        var preparing = await OrdersSeed.CreatePreparingAsync(s, "life-cancel-preparing");

        var noReason = await TryTransition(s, preparing, OrderStatus.Cancelled);
        Assert.False(noReason.IsSuccess);

        var withReason = await OrdersSeed.TransitionAsync(s, preparing, OrderStatus.Cancelled, reason: "Kitchen closed");
        Assert.Equal(OrderStatus.Cancelled, withReason.Status);
        AssertHistoryContains(withReason, OrderStatus.Preparing, OrderStatus.Cancelled);
    }

    // -- Forbidden transitions -------------------------------------------------

    [Fact]
    public async Task Forbidden_transitions_fail_with_invalid_transition()
    {
        var s = Build();

        // From PendingConfirmation: no skipping ahead.
        var pending = await OrdersSeed.CreatePendingAsync(s, "life-forbid-1");
        foreach (var target in new[] { OrderStatus.Preparing, OrderStatus.Ready, OrderStatus.Completed })
        {
            var result = await TryTransition(s, pending, target);
            Assert.False(result.IsSuccess, $"PendingConfirmation -> {target} must fail");
            Assert.Equal("orders.invalid_transition", result.Failure!.Code);
        }

        // From Confirmed: no Ready/Completed/Rejected.
        var confirmed = await OrdersSeed.CreateConfirmedAsync(s, "life-forbid-2");
        foreach (var target in new[] { OrderStatus.Ready, OrderStatus.Completed, OrderStatus.Rejected, OrderStatus.PendingConfirmation })
        {
            var result = await TryTransition(s, confirmed, target);
            Assert.False(result.IsSuccess, $"Confirmed -> {target} must fail");
            Assert.Equal("orders.invalid_transition", result.Failure!.Code);
        }

        // From Preparing: no Completed (not yet Ready), no going back.
        var preparing = await OrdersSeed.CreatePreparingAsync(s, "life-forbid-3");
        foreach (var target in new[] { OrderStatus.Completed, OrderStatus.Confirmed, OrderStatus.Rejected })
        {
            var result = await TryTransition(s, preparing, target);
            Assert.False(result.IsSuccess, $"Preparing -> {target} must fail");
            Assert.Equal("orders.invalid_transition", result.Failure!.Code);
        }

        // From Ready: no going back. (Cancelled is NOT in this list since
        // D-115 / N-08: Ready -> Cancelled is the deliberate void exit,
        // pinned by OrdersReadyExitTests — it requires a reason, so a
        // reasonless attempt fails as orders.validation, not as a success.)
        var ready = await OrdersSeed.CreateReadyAsync(s, "life-forbid-4");
        foreach (var target in new[] { OrderStatus.Preparing, OrderStatus.Rejected })
        {
            var result = await TryTransition(s, ready, target);
            Assert.False(result.IsSuccess, $"Ready -> {target} must fail");
            Assert.Equal("orders.invalid_transition", result.Failure!.Code);
        }

        // None of the failed attempts moved anything.
        Assert.Equal(OrderStatus.PendingConfirmation, (await s.Service.GetOrderAsync(pending.Id)).Value!.Status);
        Assert.Equal(OrderStatus.Confirmed, (await s.Service.GetOrderAsync(confirmed.Id)).Value!.Status);
        Assert.Equal(OrderStatus.Preparing, (await s.Service.GetOrderAsync(preparing.Id)).Value!.Status);
        Assert.Equal(OrderStatus.Ready, (await s.Service.GetOrderAsync(ready.Id)).Value!.Status);
    }

    [Fact]
    public async Task Terminal_states_have_no_exits()
    {
        var s = Build();

        var completed = await OrdersSeed.CreateCompletedAsync(s, "life-terminal-1");
        var cancelled = await OrdersSeed.TransitionAsync(s,
            await OrdersSeed.CreatePendingAsync(s, "life-terminal-2"), OrderStatus.Cancelled);
        var rejected = await OrdersSeed.TransitionAsync(s,
            await OrdersSeed.CreatePendingAsync(s, "life-terminal-3"), OrderStatus.Rejected, reason: "No riders");

        foreach (var terminal in new[] { completed, cancelled, rejected })
        {
            var result = await TryTransition(s, terminal, OrderStatus.Confirmed);
            Assert.False(result.IsSuccess, $"{terminal.Status} must be terminal");
            Assert.Equal("orders.invalid_transition", result.Failure!.Code);
        }
    }

    [Fact]
    public async Task A_delivery_order_survives_a_failed_delivery_and_completes_after_redispatch()
    {
        var s = Build();

        // Delivery-type order (ORD-17 F-3): create → confirm → prepare → ready.
        var created = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "life-delivery-1", orderType: OrderType.Delivery)
                with { DeliveryAddress = "House 12, Street 3, Lahore" });
        Assert.True(created.IsSuccess, created.Failure?.Code);
        var order = created.Value!;
        Assert.Equal((FulfillmentStatus)(int)DeliveryStatus.AwaitingDispatch, order.FulfillmentStatus);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Preparing);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Ready);

        async Task<OrderDetailDto> Advance(OrderDetailDto current, FulfillmentStatus target)
        {
            // Delivery fulfilment advances through the Delivery module.
            var result = await s.Delivery.TransitionAsync(current.Id,
                new DeliveryTransitionRequest((DeliveryStatus)(int)target));
            Assert.True(result.IsSuccess, result.Failure?.Code);
            return (await s.Service.GetOrderAsync(current.Id)).Value!;
        }

        order = await Advance(order, (FulfillmentStatus)(int)DeliveryStatus.Dispatched);
        order = await Advance(order, (FulfillmentStatus)(int)DeliveryStatus.DeliveryFailed);
        Assert.Equal((FulfillmentStatus)(int)DeliveryStatus.DeliveryFailed, order.FulfillmentStatus);
        // The failed attempt is NOT a dead end and NOT completable: re-dispatch
        // is the retry, and only Delivered opens Completed.
        order = await Advance(order, (FulfillmentStatus)(int)DeliveryStatus.Dispatched);
        order = await Advance(order, (FulfillmentStatus)(int)DeliveryStatus.Delivered);
        order = await OrdersSeed.CollectCodAsync(s, order); // D-149
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Completed);

        Assert.Equal(OrderStatus.Completed, order.Status);
        Assert.Equal((FulfillmentStatus)(int)DeliveryStatus.Delivered, order.FulfillmentStatus);
    }

    // -- Fulfillment gate on Completed (§8) -------------------------------------

    [Fact]
    public async Task Completed_is_blocked_before_fulfillment_is_terminal()
    {
        var s = Build();
        var ready = await OrdersSeed.CreateReadyAsync(s, "life-fulfillment-gate");

        // Still AwaitingPickup: handover has not happened, so Completed is not
        // a legal transition even though Ready -> Completed is in the table.
        Assert.Equal(FulfillmentStatus.AwaitingPickup, ready.FulfillmentStatus);
        var result = await TryTransition(s, ready, OrderStatus.Completed);

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.invalid_transition", result.Failure!.Code);
        Assert.Equal(OrderStatus.Ready, (await s.Service.GetOrderAsync(ready.Id)).Value!.Status);
    }

    [Fact]
    public async Task Fulfillment_cannot_advance_before_ready()
    {
        var s = Build();
        var confirmed = await OrdersSeed.CreateConfirmedAsync(s, "life-fulfillment-early");

        var result = await s.Service.AdvanceFulfillmentAsync(confirmed.Id,
            new AdvanceFulfillmentRequest(TargetStatus: FulfillmentStatus.HandedOver, ExpectedConcurrencyStamp: confirmed.ConcurrencyStamp));

        Assert.False(result.IsSuccess);
        Assert.Equal(FulfillmentStatus.AwaitingPickup,
            (await s.Service.GetOrderAsync(confirmed.Id)).Value!.FulfillmentStatus);
    }

    // -- Optimistic concurrency ---------------------------------------------------

    [Fact]
    public async Task A_stale_concurrency_stamp_loses_with_concurrency_conflict()
    {
        var s = Build();
        var pending = await OrdersSeed.CreatePendingAsync(s, "life-race");
        var staleStamp = pending.ConcurrencyStamp;

        var confirmed = await OrdersSeed.TransitionAsync(s, pending, OrderStatus.Confirmed);
        Assert.NotEqual(staleStamp, confirmed.ConcurrencyStamp);

        // A second writer still holding the pre-confirm stamp retries the next
        // transition: its stamp no longer matches the stored row.
        var stale = await s.Service.TransitionAsync(pending.Id,
            new OrderTransitionRequest(TargetStatus: OrderStatus.Preparing, ExpectedConcurrencyStamp: staleStamp));

        Assert.False(stale.IsSuccess);
        Assert.Equal("orders.concurrency_conflict", stale.Failure!.Code);
        Assert.Equal(OrderStatus.Confirmed, (await s.Service.GetOrderAsync(pending.Id)).Value!.Status);
    }
}
