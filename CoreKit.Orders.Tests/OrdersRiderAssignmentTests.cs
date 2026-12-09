using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Rider assignment (D-120, F4): POST /orders/{id}/delivery/assign's service
/// operation — orders.update (fresh), Delivery orders only, re-assignable
/// while non-terminal, and the rider must be a member of the ORDER's tenant
/// through the IOrdersStaffMembershipChecker port (Tenant's membership
/// truth, bridged in Integration). There is deliberately no dispatch gate:
/// one test below proves fulfillment advances with no rider assigned.
/// Same harness shape as OrdersMoneyCompositionTests.
/// COMPILE-VERIFIED ONLY — first executed verdict is CI.
/// </summary>
public sealed class OrdersRiderAssignmentTests : IDisposable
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
    private readonly FakeOrdersStaffMembershipChecker _membership = new();

    public OrdersRiderAssignmentTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker? permissions = null) => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        permissions ?? _permissions, _tenantStatus, _settings, _membership);

    private static async Task<OrderDetailDto> CreateDeliveryAsync(OrdersScenario s, string key)
    {
        var result = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, key, orderType: OrderType.Delivery) with
            { DeliveryAddress = "House 1, Street 2" });
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    private static async Task<OrderDetailDto> AdvanceAsync(OrdersScenario s, OrderDetailDto order,
        FulfillmentStatus target)
    {
        var result = await s.Service.AdvanceFulfillmentAsync(order.Id,
            new AdvanceFulfillmentRequest(TargetStatus: target, ExpectedConcurrencyStamp: order.ConcurrencyStamp));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    /// <summary>Drives a delivery order to Completed through the real
    /// lifecycle: confirm → prepare → ready → dispatch → deliver → complete.</summary>
    private static async Task<OrderDetailDto> CreateCompletedDeliveryAsync(OrdersScenario s, string key)
    {
        var order = await CreateDeliveryAsync(s, key);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Preparing);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Ready);
        order = await AdvanceAsync(s, order, FulfillmentStatus.Dispatched);
        order = await AdvanceAsync(s, order, FulfillmentStatus.Delivered);
        return await OrdersSeed.TransitionAsync(s, order, OrderStatus.Completed);
    }

    // ------------------------------------------------------------- happy path

    [Fact]
    public async Task Assigning_a_tenant_member_records_rider_timestamp_and_actor_and_shows_on_detail()
    {
        var s = Build();
        var rider = Guid.NewGuid();
        _membership.AddMember(s.TenantId, rider);
        var order = await CreateDeliveryAsync(s, "rider-1");

        var assigned = await s.Service.AssignRiderAsync(order.Id, new AssignOrderRiderRequest(rider));

        Assert.True(assigned.IsSuccess, assigned.Failure?.Code);
        Assert.Equal(rider, assigned.Value!.AssignedRiderUserId);
        Assert.Equal(_time.Now.UtcDateTime, assigned.Value.AssignedRiderAtUtc);
        Assert.Equal(_actor, assigned.Value.AssignedRiderByUserId);
        // The membership port was asked about THIS tenant and THIS rider.
        Assert.Contains((s.TenantId, rider), _membership.Calls);

        // Visible on a fresh detail read and on the list projection.
        var reread = await s.Service.GetOrderAsync(order.Id);
        Assert.True(reread.IsSuccess, reread.Failure?.Code);
        Assert.Equal(rider, reread.Value!.AssignedRiderUserId);
        var list = await s.Service.ListOrdersAsync(new OrderListQuery());
        Assert.Equal(rider, Assert.Single(list.Items).AssignedRiderUserId);
    }

    [Fact]
    public async Task Reassigning_while_the_order_is_active_replaces_the_rider()
    {
        var s = Build();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        _membership.AddMember(s.TenantId, first);
        _membership.AddMember(s.TenantId, second);
        var order = await CreateDeliveryAsync(s, "rider-2");

        var a = await s.Service.AssignRiderAsync(order.Id, new AssignOrderRiderRequest(first));
        Assert.True(a.IsSuccess, a.Failure?.Code);
        var b = await s.Service.AssignRiderAsync(order.Id, new AssignOrderRiderRequest(second));

        Assert.True(b.IsSuccess, b.Failure?.Code);
        Assert.Equal(second, b.Value!.AssignedRiderUserId);
    }

    [Fact]
    public async Task Unassigning_with_a_null_rider_clears_the_assignment_without_a_membership_check()
    {
        var s = Build();
        var rider = Guid.NewGuid();
        _membership.AddMember(s.TenantId, rider);
        var order = await CreateDeliveryAsync(s, "rider-3");
        var assigned = await s.Service.AssignRiderAsync(order.Id, new AssignOrderRiderRequest(rider));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Code);
        _membership.Calls.Clear();

        var unassigned = await s.Service.AssignRiderAsync(order.Id, new AssignOrderRiderRequest(null));

        Assert.True(unassigned.IsSuccess, unassigned.Failure?.Code);
        Assert.Null(unassigned.Value!.AssignedRiderUserId);
        Assert.Null(unassigned.Value.AssignedRiderAtUtc);
        Assert.Null(unassigned.Value.AssignedRiderByUserId);
        // Unassignment names no rider, so membership is never consulted.
        Assert.Empty(_membership.Calls);
    }

    // ------------------------------------------------------------- membership

    [Fact]
    public async Task A_rider_who_is_not_a_tenant_member_is_rejected()
    {
        var s = Build();
        var order = await CreateDeliveryAsync(s, "rider-4");

        var result = await s.Service.AssignRiderAsync(order.Id, new AssignOrderRiderRequest(Guid.NewGuid()));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.rider_not_member", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
        var reread = await s.Service.GetOrderAsync(order.Id);
        Assert.Null(reread.Value!.AssignedRiderUserId);
    }

    [Fact]
    public async Task A_member_of_another_tenant_is_rejected_as_a_rider()
    {
        var s = Build();
        var rider = Guid.NewGuid();
        // A real staff member — of someone ELSE's tenant.
        _membership.AddMember(Guid.NewGuid(), rider);
        var order = await CreateDeliveryAsync(s, "rider-5");

        var result = await s.Service.AssignRiderAsync(order.Id, new AssignOrderRiderRequest(rider));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.rider_not_member", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task An_unanswerable_membership_check_fails_closed()
    {
        var s = Build();
        var rider = Guid.NewGuid();
        _membership.AddMember(s.TenantId, rider);
        _membership.ThrowOnCheck = true;
        var order = await CreateDeliveryAsync(s, "rider-6");

        var result = await s.Service.AssignRiderAsync(order.Id, new AssignOrderRiderRequest(rider));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.rider_not_member", result.Failure!.Code);
    }

    // ------------------------------------------------------------ order shape

    [Fact]
    public async Task Assigning_a_rider_to_a_takeaway_order_is_a_validation_failure()
    {
        var s = Build();
        var rider = Guid.NewGuid();
        _membership.AddMember(s.TenantId, rider);
        var order = await OrdersSeed.CreatePendingAsync(s, "rider-7");

        var result = await s.Service.AssignRiderAsync(order.Id, new AssignOrderRiderRequest(rider));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Assigning_a_rider_to_a_completed_order_is_rejected()
    {
        var s = Build();
        var rider = Guid.NewGuid();
        _membership.AddMember(s.TenantId, rider);
        var order = await CreateCompletedDeliveryAsync(s, "rider-8");

        var result = await s.Service.AssignRiderAsync(order.Id, new AssignOrderRiderRequest(rider));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.invalid_transition", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Assigning_a_rider_after_delivery_is_rejected_even_before_completion()
    {
        var s = Build();
        var rider = Guid.NewGuid();
        _membership.AddMember(s.TenantId, rider);
        var order = await CreateDeliveryAsync(s, "rider-9");
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Preparing);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Ready);
        order = await AdvanceAsync(s, order, FulfillmentStatus.Dispatched);
        order = await AdvanceAsync(s, order, FulfillmentStatus.Delivered);

        var result = await s.Service.AssignRiderAsync(order.Id, new AssignOrderRiderRequest(rider));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.invalid_transition", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Assigning_a_rider_to_a_missing_order_is_not_found()
    {
        var s = Build();
        _ = s; // scenario built for its registrations; the id below is unknown

        var result = await s.Service.AssignRiderAsync(Guid.NewGuid(), new AssignOrderRiderRequest(Guid.NewGuid()));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    // -------------------------------------------------------------- permission

    [Fact]
    public async Task Assignment_without_orders_update_is_forbidden()
    {
        // Every permission EXCEPT orders.update.
        var permissions = new FakeOrdersPermissionChecker(allowAll: false,
            OrdersPermissionNames.View, OrdersPermissionNames.Create,
            OrdersPermissionNames.KitchenView, OrdersPermissionNames.KitchenUpdate,
            OrdersPermissionNames.PaymentsConfirm, OrdersPermissionNames.BillingView);
        var s = Build(permissions);
        var rider = Guid.NewGuid();
        _membership.AddMember(s.TenantId, rider);
        var order = await CreateDeliveryAsync(s, "rider-10");

        var result = await s.Service.AssignRiderAsync(order.Id, new AssignOrderRiderRequest(rider));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.forbidden", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
        // The write used the FRESH (cache-bypassing) check.
        Assert.Contains(OrdersPermissionNames.Update, permissions.FreshChecks);
    }

    // ------------------------------------------------------------ no gate pin

    [Fact]
    public async Task Fulfillment_advances_without_any_rider_assigned()
    {
        // D-120 records NO dispatch gate: an unassigned delivery order can
        // still be dispatched and delivered (the owner delivers personally).
        var s = Build();
        var order = await CreateDeliveryAsync(s, "rider-11");
        Assert.Null(order.AssignedRiderUserId);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Preparing);
        order = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Ready);

        var dispatched = await AdvanceAsync(s, order, FulfillmentStatus.Dispatched);
        Assert.Equal(FulfillmentStatus.Dispatched, dispatched.FulfillmentStatus);
        var delivered = await AdvanceAsync(s, dispatched, FulfillmentStatus.Delivered);
        Assert.Equal(FulfillmentStatus.Delivered, delivered.FulfillmentStatus);
    }
}
