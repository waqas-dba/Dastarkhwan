using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// D-115 (N-04): the paid-order money path. Before the fix a fully-paid
/// order could be cancelled with the collected cash stranded —
/// PaymentStatus.Refunded existed in the enum but was never assigned
/// anywhere. Now: (a) cancel/reject is refused while collected money is
/// unrefunded (orders.refund_required); (b) RefundPaymentAsync records the
/// refund as an append-only Refunded payment row (the audit record),
/// accumulates AmountRefunded, assigns PaymentStatus.Refunded on a full
/// refund, and cannot double-refund; (c) the summary keeps held cash on
/// cancelled/rejected orders visible (HeldOnCancelledAmount) instead of
/// dropping it from every money figure.
/// </summary>
public sealed class OrdersRefundTests : IDisposable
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

    public OrdersRefundTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker permissions) => OrdersSeed.Build(_db, _tenant, _time, _actor,
        _stores, _lookup, _validator, _availability, _menuReader, permissions, _tenantStatus);

    private static RefundOrderPaymentRequest Refund(decimal amount, string key)
        => new(Amount: amount, Method: OrderPaymentMethod.Cash, IdempotencyKey: key);

    private async Task<OrderDetailDto> CreatePaidAsync(OrdersScenario s, string key)
    {
        var order = await OrdersSeed.CreateConfirmedAsync(s, key);
        var paid = await s.Service.RecordPaymentAsync(order.Id,
            new RecordOrderPaymentRequest(Amount: order.Total, Method: OrderPaymentMethod.Cash,
                IdempotencyKey: key + "-collection"));
        Assert.True(paid.IsSuccess, paid.Failure?.Code);
        return paid.Value!;
    }

    [Fact]
    public async Task A_paid_order_cannot_be_cancelled_or_rejected_until_the_money_is_refunded()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));

        // Cancel leg: a paid CONFIRMED order (Confirmed -> Cancelled is a
        // legal transition) is blocked by the refund guard.
        var paid = await CreatePaidAsync(s, "ref-block");
        var cancel = await s.Service.TransitionAsync(paid.Id,
            new OrderTransitionRequest(TargetStatus: OrderStatus.Cancelled, Reason: "Customer asked",
                ExpectedConcurrencyStamp: paid.ConcurrencyStamp));
        Assert.False(cancel.IsSuccess);
        Assert.Equal("orders.refund_required", cancel.Failure!.Code);

        var after = await s.Service.GetOrderAsync(paid.Id);
        Assert.Equal(OrderStatus.Confirmed, after.Value!.Status);
        Assert.Equal(PaymentStatus.Paid, after.Value.PaymentStatus);

        // Reject leg: rejection is legal only from PendingConfirmation, and
        // payment is collectable in that state (review N-04) — a paid
        // pending order is blocked by the same guard.
        var pending = await OrdersSeed.CreatePendingAsync(s, "ref-block-reject");
        var pendingPaid = await s.Service.RecordPaymentAsync(pending.Id,
            new RecordOrderPaymentRequest(Amount: pending.Total, Method: OrderPaymentMethod.Cash,
                IdempotencyKey: "ref-block-reject-collection"));
        Assert.True(pendingPaid.IsSuccess, pendingPaid.Failure?.Code);

        var reject = await s.Service.TransitionAsync(pending.Id,
            new OrderTransitionRequest(TargetStatus: OrderStatus.Rejected, Reason: "Cannot serve",
                ExpectedConcurrencyStamp: pendingPaid.Value!.ConcurrencyStamp));
        Assert.False(reject.IsSuccess);
        Assert.Equal("orders.refund_required", reject.Failure!.Code);

        var afterReject = await s.Service.GetOrderAsync(pending.Id);
        Assert.Equal(OrderStatus.PendingConfirmation, afterReject.Value!.Status);
        Assert.Equal(PaymentStatus.Paid, afterReject.Value.PaymentStatus);
    }

    [Fact]
    public async Task A_full_refund_marks_the_order_refunded_and_then_cancellation_is_allowed()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var paid = await CreatePaidAsync(s, "ref-full");

        var refunded = await s.Service.RefundPaymentAsync(paid.Id, Refund(paid.Total, "ref-full-refund"));

        Assert.True(refunded.IsSuccess, refunded.Failure?.Code);
        Assert.Equal(PaymentStatus.Refunded, refunded.Value!.PaymentStatus);
        Assert.Equal(paid.Total, refunded.Value.AmountRefunded);
        Assert.Equal(paid.Total, refunded.Value.AmountPaid);
        // The audit record: one Refunded payment row, stamped with the actor.
        var refundRow = Assert.Single(refunded.Value.Payments, p => p.Status == PaymentStatus.Refunded);
        Assert.Equal(paid.Total, refundRow.Amount);
        Assert.Equal(_actor, refundRow.RecordedByUserId);

        var cancelled = await s.Service.TransitionAsync(refunded.Value.Id,
            new OrderTransitionRequest(TargetStatus: OrderStatus.Cancelled, Reason: "Refunded and cancelled",
                ExpectedConcurrencyStamp: refunded.Value.ConcurrencyStamp));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Code);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Value!.Status);
        Assert.Equal(PaymentStatus.Refunded, cancelled.Value.PaymentStatus);
    }

    [Fact]
    public async Task A_partial_refund_keeps_the_block_until_the_remainder_is_handed_back()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var paid = await CreatePaidAsync(s, "ref-partial");
        var half = paid.Total / 2m;

        var first = await s.Service.RefundPaymentAsync(paid.Id, Refund(half, "ref-partial-1"));
        Assert.True(first.IsSuccess, first.Failure?.Code);
        // Not fully handed back: still Paid, and cancellation still blocked.
        Assert.Equal(PaymentStatus.Paid, first.Value!.PaymentStatus);

        var cancel = await s.Service.TransitionAsync(paid.Id,
            new OrderTransitionRequest(TargetStatus: OrderStatus.Cancelled, Reason: "Half refunded",
                ExpectedConcurrencyStamp: first.Value.ConcurrencyStamp));
        Assert.False(cancel.IsSuccess);
        Assert.Equal("orders.refund_required", cancel.Failure!.Code);

        var second = await s.Service.RefundPaymentAsync(paid.Id, Refund(paid.Total - half, "ref-partial-2"));
        Assert.True(second.IsSuccess, second.Failure?.Code);
        Assert.Equal(PaymentStatus.Refunded, second.Value!.PaymentStatus);
        Assert.Equal(paid.Total, second.Value.AmountRefunded);
    }

    [Fact]
    public async Task Refunding_more_than_collected_or_twice_is_refused_and_replays_are_safe()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var paid = await CreatePaidAsync(s, "ref-double");

        var tooMuch = await s.Service.RefundPaymentAsync(paid.Id, Refund(paid.Total + 1m, "ref-double-over"));
        Assert.False(tooMuch.IsSuccess);
        Assert.Equal("orders.invalid_amount", tooMuch.Failure!.Code);

        var refund = await s.Service.RefundPaymentAsync(paid.Id, Refund(paid.Total, "ref-double-key"));
        Assert.True(refund.IsSuccess, refund.Failure?.Code);

        // Replay of the same key + details: the recorded refund, no new row.
        var replay = await s.Service.RefundPaymentAsync(paid.Id, Refund(paid.Total, "ref-double-key"));
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Single(replay.Value!.Payments, p => p.Status == PaymentStatus.Refunded);

        // Same key, different details: a conflict, not a second refund.
        var conflict = await s.Service.RefundPaymentAsync(paid.Id, Refund(1m, "ref-double-key"));
        Assert.False(conflict.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", conflict.Failure!.Code);

        // A fresh key after a full refund: nothing left to hand back.
        var again = await s.Service.RefundPaymentAsync(paid.Id, Refund(1m, "ref-double-new-key"));
        Assert.False(again.IsSuccess);
        Assert.Equal("orders.nothing_to_refund", again.Failure!.Code);
    }

    [Fact]
    public async Task A_payment_recording_cannot_replay_against_a_refund_row_with_the_same_key()
    {
        // Review M-1 (D-115): the (order, key) index spans collections and
        // refunds; a collection attempt reusing a REFUND row's key must be a
        // conflict, never a silent success with no payment recorded.
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var paid = await CreatePaidAsync(s, "ref-keyreuse");
        var refund = await s.Service.RefundPaymentAsync(paid.Id, Refund(paid.Total, "ref-keyreuse-refund"));
        Assert.True(refund.IsSuccess, refund.Failure?.Code);

        var reuse = await s.Service.RecordPaymentAsync(paid.Id,
            new RecordOrderPaymentRequest(Amount: paid.Total, Method: OrderPaymentMethod.Cash,
                IdempotencyKey: "ref-keyreuse-refund"));

        Assert.False(reuse.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", reuse.Failure!.Code);
        var after = await s.Service.GetOrderAsync(paid.Id);
        Assert.Equal(PaymentStatus.Refunded, after.Value!.PaymentStatus);
    }

    [Fact]
    public async Task A_fully_refunded_live_order_can_be_paid_again()
    {
        // Review follow-up (D-115): outstanding is net of refunds, so money
        // handed back on an order that is still live is collectable again.
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));
        var paid = await CreatePaidAsync(s, "ref-repay");
        var refund = await s.Service.RefundPaymentAsync(paid.Id, Refund(paid.Total, "ref-repay-refund"));
        Assert.True(refund.IsSuccess, refund.Failure?.Code);
        Assert.Equal(PaymentStatus.Refunded, refund.Value!.PaymentStatus);

        var repaid = await s.Service.RecordPaymentAsync(paid.Id,
            new RecordOrderPaymentRequest(Amount: paid.Total, Method: OrderPaymentMethod.Cash,
                IdempotencyKey: "ref-repay-second-collection"));

        Assert.True(repaid.IsSuccess, repaid.Failure?.Code);
        Assert.Equal(PaymentStatus.Paid, repaid.Value!.PaymentStatus);
    }

    [Fact]
    public async Task Recording_a_refund_requires_the_payments_confirm_permission_checked_fresh()
    {
        var permissions = new FakeOrdersPermissionChecker(allowAll: false,
            OrdersPermissionNames.View, OrdersPermissionNames.Create, OrdersPermissionNames.Update,
            OrdersPermissionNames.KitchenView, OrdersPermissionNames.KitchenUpdate);
        var s = Build(permissions);
        // Collection is also payments.confirm-gated, so seed the paid state
        // by granting the permission for the collection, then revoking it.
        permissions.FreshAllowed.Add(OrdersPermissionNames.PaymentsConfirm);
        var paid = await CreatePaidAsync(s, "ref-perm");
        permissions.FreshAllowed.Remove(OrdersPermissionNames.PaymentsConfirm);

        var result = await s.Service.RefundPaymentAsync(paid.Id, Refund(paid.Total, "ref-perm-refund"));

        Assert.False(result.IsSuccess);
        Assert.Equal(403, result.Failure!.HttpStatus);
        var after = await s.Service.GetOrderAsync(paid.Id);
        Assert.Equal(PaymentStatus.Paid, after.Value!.PaymentStatus);
        Assert.Equal(0m, after.Value.AmountRefunded);
    }

    [Fact]
    public async Task The_summary_reports_refunds_and_held_cash_on_cancelled_orders()
    {
        var s = Build(new FakeOrdersPermissionChecker(allowAll: true));

        // A: paid, fully refunded, then cancelled — RefundedAmount carries
        // the handed-back money; nothing is held.
        var paidA = await CreatePaidAsync(s, "ref-sum-a");
        var refundedA = await s.Service.RefundPaymentAsync(paidA.Id, Refund(paidA.Total, "ref-sum-a-refund"));
        Assert.True(refundedA.IsSuccess, refundedA.Failure?.Code);
        await OrdersSeed.TransitionAsync(s, refundedA.Value!, OrderStatus.Cancelled, reason: "Refunded");

        // B (legacy shape, pre-D-115): a cancelled order still holding
        // collected cash. No current service path can create this state —
        // that is the point of the fix — so the row is written directly to
        // model the historical data the summary must not hide.
        _db.Orders.Add(new Order
        {
            Id = Guid.NewGuid(),
            TenantId = s.TenantId,
            StoreId = s.StoreId,
            BranchId = s.BranchId,
            OrderNumber = "DK-main-20261208-0099",
            Channel = OrderChannel.Staff,
            OrderType = OrderType.Takeaway,
            OrderStatus = OrderStatus.Cancelled,
            PaymentStatus = PaymentStatus.Paid,
            FulfillmentStatus = FulfillmentStatus.AwaitingPickup,
            CustomerName = "Legacy Customer",
            CustomerPhone = "+923001234567",
            Subtotal = 700m,
            DeliveryCharge = 0m,
            Total = 700m,
            Currency = "PKR",
            AmountPaid = 700m,
            AmountRefunded = 200m,
            IdempotencyKey = "ref-sum-legacy",
            IdempotencyFingerprint = new string('a', 64),
            ConcurrencyStamp = Guid.NewGuid(),
            CreatedAtUtc = new DateTime(2026, 12, 8, 11, 0, 0, DateTimeKind.Utc),
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var summary = await s.Service.GetOrderSummaryAsync(
            new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc));

        Assert.True(summary.IsSuccess, summary.Failure?.Code);
        var report = summary.Value!;
        // Held = B's un-refunded 500 (700 collected − 200 already back);
        // A's money was fully handed back, so it is not held.
        Assert.Equal(500m, report.HeldOnCancelledAmount);
        // Refunded across the range: A's full refund + B's partial 200.
        Assert.Equal(paidA.Total + 200m, report.RefundedAmount);
        // The legacy held cash does NOT leak into collected/outstanding,
        // which remain live-order figures.
        Assert.Equal(0m, report.CollectedAmount);
        Assert.Equal(0m, report.OutstandingAmount);
    }
}
