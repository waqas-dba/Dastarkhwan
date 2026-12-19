using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// The payment boundary (design §8/§10, ORD-07): a cash order starts Unpaid
/// and stays Unpaid until an authorized staff member records collection
/// through the payments.confirm-gated, append-only, idempotency-keyed
/// recording path; Paid is set by that path alone. Amounts obey the D-100
/// money standard — more than two decimal places, negative and zero amounts
/// are rejected, never rounded. Partial/split payments are out of scope
/// (PR §8), so collection is for the full outstanding amount.
/// </summary>
public sealed class OrdersPaymentTests : IDisposable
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
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();

    public OrdersPaymentTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker permissions) => OrdersSeed.Build(_db, _tenant, _time, _actor,
        _stores, _lookup, _validator, _availability, _menuReader, permissions, _tenantStatus);

    private static RecordOrderPaymentRequest Payment(decimal amount, string key, string? reference = null)
        => new(Amount: amount, Method: OrderPaymentMethod.Cash, IdempotencyKey: key, Reference: reference);

    [Fact]
    public async Task A_cash_order_starts_unpaid_and_recording_collection_marks_it_paid()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var order = await OrdersSeed.CreateConfirmedAsync(s, "pay-1");
        Assert.Equal(PaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Equal(0m, order.AmountPaid);

        var paid = await s.Service.RecordPaymentAsync(order.Id, Payment(order.Total, "pay-1-collection"));

        Assert.True(paid.IsSuccess, paid.Failure?.Code);
        Assert.Equal(PaymentStatus.Paid, paid.Value!.PaymentStatus);
        Assert.Equal(order.Total, paid.Value.AmountPaid);
        var payment = Assert.Single(paid.Value.Payments);
        Assert.Equal(OrderPaymentMethod.Cash, payment.Method);
        Assert.Equal(order.Total, payment.Amount);
        Assert.True(payment.RecordedByUserId == _actor);
    }

    [Fact]
    public async Task Payment_key_reused_on_another_order_conflicts_and_records_nothing()
    {
        // P1 payload binding: keys are tenant-scoped, so the same key on
        // a second order is a different payload (409), not a second
        // silent payment; the identical replay still succeeds.
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var first = await OrdersSeed.CreateConfirmedAsync(s, "pay-x1");
        var second = await OrdersSeed.CreateConfirmedAsync(s, "pay-x2");
        Assert.True((await s.Service.RecordPaymentAsync(first.Id, Payment(first.Total, "shared-key"))).IsSuccess);
        var replay = await s.Service.RecordPaymentAsync(first.Id, Payment(first.Total, "shared-key"));
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        var reuse = await s.Service.RecordPaymentAsync(second.Id, Payment(second.Total, "shared-key"));
        Assert.False(reuse.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", reuse.Failure!.Code);
        var after = await s.Service.GetOrderAsync(second.Id);
        Assert.Equal(PaymentStatus.Unpaid, after.Value!.PaymentStatus);
        Assert.Empty(after.Value.Payments);
    }

    [Fact]
    public async Task A_duplicate_full_collection_is_rejected()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var order = await OrdersSeed.CreateConfirmedAsync(s, "pay-2");
        var first = await s.Service.RecordPaymentAsync(order.Id, Payment(order.Total, "pay-2-first"));
        Assert.True(first.IsSuccess, first.Failure?.Code);

        // A second, distinct collection attempt for the full amount: the order
        // is already Paid and there is nothing outstanding to collect.
        var duplicate = await s.Service.RecordPaymentAsync(order.Id, Payment(order.Total, "pay-2-second"));

        Assert.False(duplicate.IsSuccess);
        var after = await s.Service.GetOrderAsync(order.Id);
        Assert.Equal(PaymentStatus.Paid, after.Value!.PaymentStatus);
        Assert.Single(after.Value.Payments);
    }

    [Fact]
    public async Task Replaying_the_same_payment_key_returns_the_recorded_payment_without_duplicating_it()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var order = await OrdersSeed.CreateConfirmedAsync(s, "pay-3");

        var first = await s.Service.RecordPaymentAsync(order.Id, Payment(order.Total, "pay-3-key"));
        var replay = await s.Service.RecordPaymentAsync(order.Id, Payment(order.Total, "pay-3-key"));

        Assert.True(first.IsSuccess, first.Failure?.Code);
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Single(replay.Value!.Payments);
        Assert.Equal(order.Total, replay.Value.AmountPaid);
    }

    [Fact]
    public async Task Invalid_amounts_are_rejected_never_rounded_and_record_nothing()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var order = await OrdersSeed.CreateConfirmedAsync(s, "pay-4");

        foreach (var (amount, key) in new[] { (10.999m, "pay-4-3dp"), (-5m, "pay-4-negative"), (0m, "pay-4-zero") })
        {
            var result = await s.Service.RecordPaymentAsync(order.Id, Payment(amount, key));
            Assert.False(result.IsSuccess, $"amount {amount} must be rejected");
        }

        var after = await s.Service.GetOrderAsync(order.Id);
        Assert.Equal(PaymentStatus.Unpaid, after.Value!.PaymentStatus);
        Assert.Equal(0m, after.Value.AmountPaid);
        Assert.Empty(after.Value.Payments);
    }

    [Fact]
    public async Task Recording_a_payment_requires_the_payments_confirm_permission_checked_fresh()
    {
        // Everything except payments.confirm: creation works, collection must not.
        var permissions = new FakeOrdersPermissionChecker(allowAll: false,
            OrdersPermissionNames.View, OrdersPermissionNames.Create, OrdersPermissionNames.Update,
            OrdersPermissionNames.KitchenView, OrdersPermissionNames.KitchenUpdate);
        var s = Build(permissions);
        var order = await OrdersSeed.CreateConfirmedAsync(s, "pay-5");

        var result = await s.Service.RecordPaymentAsync(order.Id, Payment(order.Total, "pay-5-collection"));

        Assert.False(result.IsSuccess);
        // The denial came through the FRESH (cache-bypassing) check — the house
        // rule for write permissions — not the standard one.
        Assert.Contains(OrdersPermissionNames.PaymentsConfirm, permissions.FreshChecks);
        var after = await s.Service.GetOrderAsync(order.Id);
        Assert.Equal(PaymentStatus.Unpaid, after.Value!.PaymentStatus);
        Assert.Empty(after.Value.Payments);
    }

    [Fact]
    public async Task A_payment_against_a_cancelled_order_is_rejected()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var pending = await OrdersSeed.CreatePendingAsync(s, "pay-cancelled-1");
        var cancelled = await OrdersSeed.TransitionAsync(s, pending, OrderStatus.Cancelled);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Status);

        var result = await s.Service.RecordPaymentAsync(cancelled.Id, Payment(cancelled.Total, "pay-cancelled-1-collection"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.invalid_transition", result.Failure!.Code);
        var after = await s.Service.GetOrderAsync(cancelled.Id);
        Assert.Equal(PaymentStatus.Unpaid, after.Value!.PaymentStatus);
        Assert.Empty(after.Value.Payments);
    }

    [Fact]
    public async Task Order_status_transitions_never_set_paid_by_themselves()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));

        // Walk the whole lifecycle without recording any collection: the order
        // completes still Unpaid — Paid is the payment path's alone (§8).
        var completed = await OrdersSeed.CreateCompletedAsync(s, "pay-6");

        Assert.Equal(OrderStatus.Completed, completed.Status);
        Assert.Equal(PaymentStatus.Unpaid, completed.PaymentStatus);
        Assert.Empty(completed.Payments);
    }
}
