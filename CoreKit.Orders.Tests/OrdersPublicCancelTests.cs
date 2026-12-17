using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Customer self-service cancellation (A-11, D-129 — PRD §4; S-01):
/// the public plane's one write. A customer cancels their OWN order with
/// the status lookup's credential (order number + phone + the per-order
/// access token issued at placement), only from
/// PendingConfirmation and only while no collected money is outstanding
/// (the D-115 refund gate). The cancel writes the standard history row
/// with ActorKind = Customer (the enum value's first use) and stages the
/// same OrderCancelled staff notification as a staff cancel, in the same
/// transaction. Lookup failures are the status plane's one identical
/// orders.not_found; dine-in session orders are excluded. Every scenario
/// is driven through the real placement / transition / payment surfaces,
/// never seeded rows.
/// </summary>
public sealed class OrdersPublicCancelTests : IDisposable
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
    private readonly FakeBranchOrderingSettingsReader _settings = new();
    private readonly FakeOrdersStaffMembershipChecker _membership = new();
    private readonly FakeTableContextResolver _tableContexts = new();
    private readonly Guid _tableId = Guid.NewGuid();

    public OrdersPublicCancelTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings, _membership, _tableContexts);

    private async Task<PublicOrderPlacementDto> PlacePublicAsync(OrdersScenario s, string key)
    {
        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, OrdersSeed.PublicRequest(s, key));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        return placed.Value!;
    }

    private async Task<OrderDetailDto> FindByNumberAsync(OrdersScenario s, string orderNumber)
    {
        var page = await s.Service.ListOrdersAsync(new OrderListQuery(Search: orderNumber));
        var summary = Assert.Single(page.Items);
        var detail = await s.Service.GetOrderAsync(summary.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        return detail.Value!;
    }

    [Fact]
    public async Task A_customer_cancels_their_own_pending_unpaid_order()
    {
        var s = Build();
        var placed = await PlacePublicAsync(s, "cx-happy");

        var cancelled = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, placed.OrderNumber,
            new PublicOrderCancelRequest("03007654321", "Ordered by mistake", placed.AccessToken));

        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Code);
        Assert.Equal(placed.OrderNumber, cancelled.Value!.OrderNumber);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Value.Status);
        Assert.Equal(PaymentStatus.Unpaid, cancelled.Value.PaymentStatus);

        // The status lookup — the same credential — now shows Cancelled,
        // and the returned projection is exactly that lookup's shape.
        var status = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, placed.OrderNumber, "03007654321", placed.AccessToken);
        Assert.True(status.IsSuccess, status.Failure?.Code);
        Assert.Equal(status.Value, cancelled.Value);
    }

    [Fact]
    public async Task The_cancel_writes_a_customer_history_row_and_stages_the_staff_notification()
    {
        var s = Build();
        var placed = await PlacePublicAsync(s, "cx-audit");

        var cancelled = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, placed.OrderNumber,
            new PublicOrderCancelRequest("03007654321", "Changed my mind", placed.AccessToken));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Code);

        var detail = await FindByNumberAsync(s, placed.OrderNumber);
        var entry = Assert.Single(detail.History,
            h => h.Kind == OrderHistoryKind.Status && h.ToStatus == OrderStatus.Cancelled);
        Assert.Equal(OrderStatus.PendingConfirmation, entry.FromStatus);
        Assert.Equal(OrderActorKind.Customer, entry.ActorKind);
        Assert.Null(entry.ActorUserId);
        Assert.Equal("Changed my mind", entry.Reason);

        var inbox = await s.Service.ListOrderNotificationsAsync(1, 20);
        // The placement's NewOrder notification is in the inbox too; the
        // cancel staged exactly one OrderCancelled row beside it.
        var notification = Assert.Single(inbox.Items,
            n => n.OrderId == detail.Id && n.Kind == OrderNotificationKind.OrderCancelled);
        Assert.Equal(detail.Id, notification.OrderId);
    }

    [Fact]
    public async Task A_found_order_that_is_no_longer_pending_answers_invalid_transition()
    {
        var s = Build();

        // Confirmed by staff: the customer window has closed.
        var confirmedPlaced = await PlacePublicAsync(s, "cx-late-confirmed");
        var confirmed = await FindByNumberAsync(s, confirmedPlaced.OrderNumber);
        await OrdersSeed.TransitionAsync(s, confirmed, OrderStatus.Confirmed);
        var lateConfirm = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, confirmedPlaced.OrderNumber,
            new PublicOrderCancelRequest("03007654321", AccessToken: confirmedPlaced.AccessToken));
        Assert.False(lateConfirm.IsSuccess);
        Assert.Equal("orders.invalid_transition", lateConfirm.Failure!.Code);
        Assert.Equal(409, lateConfirm.Failure.HttpStatus);

        // Double cancel: the second attempt is the same honest answer
        // (the operation is naturally idempotent in effect).
        var placed = await PlacePublicAsync(s, "cx-late-double");
        var first = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, placed.OrderNumber,
            new PublicOrderCancelRequest("03007654321", AccessToken: placed.AccessToken));
        Assert.True(first.IsSuccess, first.Failure?.Code);
        var second = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, placed.OrderNumber,
            new PublicOrderCancelRequest("03007654321", AccessToken: placed.AccessToken));
        Assert.False(second.IsSuccess);
        Assert.Equal("orders.invalid_transition", second.Failure!.Code);

        // Completed: far past the window. (S-01: placed publicly so the
        // cancel carries a valid access token — a staff-placed order has
        // no public credential and would answer not_found before the
        // state gate is ever reached.)
        var completedPlaced = await PlacePublicAsync(s, "cx-late-completed");
        var completed = await FindByNumberAsync(s, completedPlaced.OrderNumber);
        completed = await OrdersSeed.TransitionAsync(s, completed, OrderStatus.Confirmed);
        completed = await OrdersSeed.TransitionAsync(s, completed, OrderStatus.Preparing);
        completed = await OrdersSeed.TransitionAsync(s, completed, OrderStatus.Ready);
        var handedOver = await s.Service.AdvanceFulfillmentAsync(completed.Id,
            new AdvanceFulfillmentRequest(FulfillmentStatus.HandedOver, completed.ConcurrencyStamp));
        Assert.True(handedOver.IsSuccess, handedOver.Failure?.Code);
        completed = await OrdersSeed.TransitionAsync(s, handedOver.Value!, OrderStatus.Completed);
        var lateCompleted = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, completed.OrderNumber,
            new PublicOrderCancelRequest("03007654321", AccessToken: completedPlaced.AccessToken));
        Assert.False(lateCompleted.IsSuccess);
        Assert.Equal("orders.invalid_transition", lateCompleted.Failure!.Code);
    }

    [Fact]
    public async Task A_staff_confirm_landing_first_leaves_the_cancel_invalid_transition_with_no_customer_writes()
    {
        // R3 pre-step L4 — the deterministic form of the D-129 race: a
        // competing staff transition (confirm) lands before the customer's
        // cancel is attempted, rotating the order's concurrency stamp.
        // The harness cannot interleave INSIDE the cancel's own
        // load→save (the operation exposes no seam, and both service
        // instances share one harness database), so the confirm is
        // executed first through a second, staff-actor service instance —
        // the cancel then observes exactly the post-confirm state that
        // CancelPublicOrderAsync's in-method race re-read reports as
        // orders.invalid_transition. Pinned outcome: invalid_transition,
        // and NO customer-side writes — no Customer cancel history row
        // and no (duplicate) OrderCancelled notification.
        var s = Build();
        var placed = await PlacePublicAsync(s, "cx-race");
        var detail = await FindByNumberAsync(s, placed.OrderNumber);

        var staffService = OrdersSeed.Service(_db, _tenant, _time, Guid.NewGuid(), _stores, _lookup,
            _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings,
            _membership, _tableContexts);
        var confirmed = await staffService.TransitionAsync(detail.Id,
            new OrderTransitionRequest(TargetStatus: OrderStatus.Confirmed,
                ExpectedConcurrencyStamp: detail.ConcurrencyStamp));
        Assert.True(confirmed.IsSuccess, confirmed.Failure?.Code);
        Assert.NotEqual(detail.ConcurrencyStamp, confirmed.Value!.ConcurrencyStamp);

        var cancel = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, placed.OrderNumber,
            new PublicOrderCancelRequest("03007654321", "Changed my mind", placed.AccessToken));
        Assert.False(cancel.IsSuccess);
        Assert.Equal("orders.invalid_transition", cancel.Failure!.Code);
        Assert.Equal(409, cancel.Failure.HttpStatus);

        var after = await FindByNumberAsync(s, placed.OrderNumber);
        Assert.Equal(OrderStatus.Confirmed, after.Status);
        // No Customer CANCEL row: the only Customer-actor entry in the
        // history is the public placement's own creation row — the
        // refused cancel wrote nothing.
        Assert.DoesNotContain(after.History,
            h => h.ActorKind == OrderActorKind.Customer && h.ToStatus == OrderStatus.Cancelled);
        var inbox = await s.Service.ListOrderNotificationsAsync(1, 50);
        Assert.DoesNotContain(inbox.Items,
            n => n.OrderId == after.Id && n.Kind == OrderNotificationKind.OrderCancelled);
    }

    [Fact]
    public async Task A_paid_pending_order_is_refund_gated_until_staff_refund_it()
    {
        var s = Build();
        var placed = await PlacePublicAsync(s, "cx-paid");
        var detail = await FindByNumberAsync(s, placed.OrderNumber);

        // Staff record the full payment while the order is still pending
        // (reachable through POST /orders/{id}/payments) — the gate must
        // hold, not be assumed away.
        var paid = await s.Service.RecordPaymentAsync(detail.Id,
            new RecordOrderPaymentRequest(detail.Total, OrderPaymentMethod.Cash, "cx-paid-collection"));
        Assert.True(paid.IsSuccess, paid.Failure?.Code);

        var gated = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, placed.OrderNumber,
            new PublicOrderCancelRequest("03007654321", AccessToken: placed.AccessToken));
        Assert.False(gated.IsSuccess);
        Assert.Equal("orders.refund_required", gated.Failure!.Code);
        Assert.Equal(409, gated.Failure.HttpStatus);

        // Still pending afterwards.
        var status = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, placed.OrderNumber, "03007654321", placed.AccessToken);
        Assert.Equal(OrderStatus.PendingConfirmation, status.Value!.Status);

        // After the staff refund, the same public cancel succeeds.
        var refunded = await s.Service.RefundPaymentAsync(detail.Id,
            new RefundOrderPaymentRequest(detail.Total, OrderPaymentMethod.Cash, "cx-paid-refund"));
        Assert.True(refunded.IsSuccess, refunded.Failure?.Code);
        var cancelled = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, placed.OrderNumber,
            new PublicOrderCancelRequest("03007654321", AccessToken: placed.AccessToken));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Code);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Value!.Status);
    }

    [Fact]
    public async Task Every_lookup_failure_is_the_one_identical_not_found()
    {
        var s = Build();
        var placed = await PlacePublicAsync(s, "cx-oracle");

        var unknownStore = await s.Service.CancelPublicOrderAsync("no-such-store", placed.OrderNumber,
            new PublicOrderCancelRequest("03007654321", AccessToken: placed.AccessToken));
        var unknownNumber = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, "DK-main-19990101-9999",
            new PublicOrderCancelRequest("03007654321", AccessToken: placed.AccessToken));
        var phoneMismatch = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, placed.OrderNumber,
            new PublicOrderCancelRequest("03009999999", AccessToken: placed.AccessToken));
        var unnormalizable = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, placed.OrderNumber,
            new PublicOrderCancelRequest("not-a-phone", AccessToken: placed.AccessToken));

        // The module's oracle shape: all four failures are byte-identical
        // in code, message and status — no existence signal.
        foreach (var failure in new[] { unknownStore, unknownNumber, phoneMismatch, unnormalizable })
        {
            Assert.False(failure.IsSuccess);
            Assert.Equal("orders.not_found", failure.Failure!.Code);
            Assert.Equal("The order was not found.", failure.Failure.Message);
            Assert.Equal(404, failure.Failure.HttpStatus);
        }

        // And none of them touched the order.
        var status = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, placed.OrderNumber, "03007654321", placed.AccessToken);
        Assert.Equal(OrderStatus.PendingConfirmation, status.Value!.Status);
    }

    [Fact]
    public async Task The_cancel_accepts_any_phone_spelling_the_status_lookup_accepts()
    {
        var s = Build();
        // Placed with the 03… spelling (PublicRequest); cancelled with
        // the +92… spelling of the same number — normalization parity
        // with the status lookup.
        var placed = await PlacePublicAsync(s, "cx-spelling");

        var cancelled = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, placed.OrderNumber,
            new PublicOrderCancelRequest("+923007654321", AccessToken: placed.AccessToken));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Code);
        Assert.Equal(OrderStatus.Cancelled, cancelled.Value!.Status);
    }

    [Fact]
    public async Task A_dine_in_session_order_cannot_be_customer_cancelled()
    {
        var s = Build();
        var sessionResult = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Family", CustomerPhone: "03001234567"));
        Assert.True(sessionResult.IsSuccess, sessionResult.Failure?.Code);
        var session = sessionResult.Value!;
        // S-01: the guest places through the table QR, so the order
        // carries a public access token and the cancel below presents a
        // VALID credential — the refusal pinned here is the dine-in
        // exclusion itself, not the credential gate (a staff-added
        // session order has no token and answers not_found first).
        _tableContexts.AddTable("cx-table-token", s.TenantId, s.StoreId, s.BranchId, _tableId);
        var placed = await s.Service.PlacePublicDineInOrderAsync(new PublicDineInOrderRequest(
            "cx-table-token",
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Guest", CustomerPhone: "03007654321",
            IdempotencyKey: "cx-dine-in------", ExpectedTotal: 500m));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        var added = await FindByNumberAsync(s, placed.Value!.OrderNumber);

        var billBefore = await s.Service.GetTableSessionAsync(session.Id);
        Assert.True(billBefore.IsSuccess, billBefore.Failure?.Code);

        var cancel = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, placed.Value.OrderNumber,
            new PublicOrderCancelRequest("03007654321", AccessToken: placed.Value.AccessToken));
        Assert.False(cancel.IsSuccess);
        Assert.Equal("orders.invalid_transition", cancel.Failure!.Code);
        Assert.Equal(409, cancel.Failure.HttpStatus);

        // The session's running bill is unchanged and the order is still
        // pending on it.
        var billAfter = await s.Service.GetTableSessionAsync(session.Id);
        Assert.True(billAfter.IsSuccess, billAfter.Failure?.Code);
        Assert.Equal(billBefore.Value!.Bill.Total, billAfter.Value!.Bill.Total);
        Assert.Equal(billBefore.Value.Bill.OutstandingAmount, billAfter.Value.Bill.OutstandingAmount);
        Assert.Equal(
            billBefore.Value.Bill.Orders.Select(o => (o.OrderNumber, o.Status)),
            billAfter.Value.Bill.Orders.Select(o => (o.OrderNumber, o.Status)));
        var order = await s.Service.GetOrderAsync(added.Id);
        Assert.Equal(OrderStatus.PendingConfirmation, order.Value!.Status);
    }

    [Fact]
    public async Task A_reason_over_500_chars_is_validation_and_staff_cancel_still_writes_a_staff_row()
    {
        var s = Build();
        var placed = await PlacePublicAsync(s, "cx-reason");

        var tooLong = await s.Service.CancelPublicOrderAsync(OrdersSeed.Slug, placed.OrderNumber,
            new PublicOrderCancelRequest("03007654321", new string('x', 501), placed.AccessToken));
        Assert.False(tooLong.IsSuccess);
        Assert.Equal("orders.validation", tooLong.Failure!.Code);
        Assert.Equal(400, tooLong.Failure.HttpStatus);

        // The order survived the refused cancel and is still pending.
        var status = await s.Service.GetPublicOrderStatusAsync(
            OrdersSeed.Slug, placed.OrderNumber, "03007654321", placed.AccessToken);
        Assert.Equal(OrderStatus.PendingConfirmation, status.Value!.Status);

        // Staff-plane regression pin: a staff cancel of a pending order
        // still works and still writes ActorKind = Staff — the shared
        // write block must not drift with the customer path beside it.
        var staffOrder = await OrdersSeed.CreatePendingAsync(s, "cx-staff-regression");
        var staffCancelled = await OrdersSeed.TransitionAsync(s, staffOrder, OrderStatus.Cancelled);
        var entry = Assert.Single(staffCancelled.History,
            h => h.Kind == OrderHistoryKind.Status && h.ToStatus == OrderStatus.Cancelled);
        Assert.Equal(OrderActorKind.Staff, entry.ActorKind);
        Assert.Equal(_actor, entry.ActorUserId);
    }
}
