using CoreKit.Catalog.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Round 6 of the B-fix program (D-128): B-21(a) tenant data erasure,
/// B-24 prep-notes snapshots, B-25(c) the public receipt's refunded amount,
/// and the B-26 lifecycle pins. Same harness as the rest of the suite.
/// </summary>
public sealed class OrdersBfixRound6Tests : IDisposable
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

    public OrdersBfixRound6Tests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker? permissions = null) => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        permissions ?? _permissions, _tenantStatus);

    // ------------------------------------------------------------------ B-26
    // The recorded mapping (D-128): PendingConfirmation IS the draft-equivalent
    // and the kitchen route's Confirmed→Preparing transition IS kitchen
    // acceptance. No new states exist; these pins hold the mapping.

    [Fact]
    public async Task B26_kitchen_acceptance_is_the_confirmed_to_preparing_transition_with_the_actor_recorded()
    {
        var s = Build();
        var order = await OrdersSeed.CreateConfirmedAsync(s, "b26-accept");

        var preparing = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Preparing);

        Assert.Equal(OrderStatus.Preparing, preparing.Status);
        // The accepting user is the actor on the transition's history row —
        // kitchen acceptance is attributable, not implicit.
        var entry = Assert.Single(preparing.History,
            h => h.FromStatus == OrderStatus.Confirmed && h.ToStatus == OrderStatus.Preparing);
        Assert.Equal(_actor, entry.ActorUserId);
        Assert.Equal(OrderActorKind.Staff, entry.ActorKind);
    }

    [Fact]
    public async Task B26_no_path_reaches_preparing_without_a_confirmed_state()
    {
        var s = Build();
        var pending = await OrdersSeed.CreatePendingAsync(s, "b26-nopath");

        // The draft-equivalent (PendingConfirmation) cannot jump straight to
        // Preparing: kitchen acceptance requires the Confirmed state first.
        var direct = await s.Service.TransitionAsync(pending.Id,
            new OrderTransitionRequest(TargetStatus: OrderStatus.Preparing,
                ExpectedConcurrencyStamp: pending.ConcurrencyStamp));
        Assert.False(direct.IsSuccess);
        Assert.Equal("orders.invalid_transition", direct.Failure!.Code);
        var after = await s.Service.GetOrderAsync(pending.Id);
        Assert.Equal(OrderStatus.PendingConfirmation, after.Value!.Status);

        // The table itself has exactly one entry into Preparing.
        foreach (var from in Enum.GetValues<OrderStatus>())
        {
            if (from == OrderStatus.Confirmed) continue;
            Assert.False(OrderStatusTransitions.IsAllowed(from, OrderStatus.Preparing),
                $"{from} must not reach Preparing directly");
        }
        Assert.True(OrderStatusTransitions.IsAllowed(OrderStatus.Confirmed, OrderStatus.Preparing));
    }

    // ------------------------------------------------------------------ B-24

    [Fact]
    public async Task B24_prep_notes_snapshot_onto_the_line_and_reach_the_kitchen_but_never_the_public_receipt()
    {
        var s = Build();
        // The burger's product-level prep notes, frozen on the published read.
        _menuReader.Items[s.BurgerItemId] = new CatalogPublishedMenuItemReadDto(s.BurgerItemId, "Chicken Burger", new[] { new CatalogPublishedVariantReadDto(s.LargeVariantId, "Large") }, new[]
            {
                new CatalogPublishedModifierReadDto(s.CheeseId, "Extra Cheese", 80m),
                new CatalogPublishedModifierReadDto(s.ColaId, "Cola", 60m)
            }, "Toast the bun; extra crispy");

        var placed = await OrdersSeed.CreatePendingAsync(s, "b24-prep");
        var line = Assert.Single(placed.Items);
        Assert.Equal("Toast the bun; extra crispy", line.PrepNotes);

        // The kitchen projection carries the snapshot.
        var confirmed = await OrdersSeed.TransitionAsync(s, placed, OrderStatus.Confirmed);
        var queue = await s.Service.GetKitchenQueueAsync(s.BranchId);
        Assert.True(queue.IsSuccess, queue.Failure?.Code);
        var kitchenLine = Assert.Single(Assert.Single(queue.Value!.Orders).Items);
        Assert.Equal("Toast the bun; extra crispy", kitchenLine.PrepNotes);

        // The public receipt's line type has no prep-notes member at all —
        // the staff-only rule is structural, not a projection discipline.
        Assert.Null(typeof(PublicOrderReceiptItemDto).GetProperty("PrepNotes"));
        Assert.Null(typeof(PublicOrderReceiptDto).GetProperty("PrepNotes"));
    }

    // ------------------------------------------------------------------ B-25(c)

    [Fact]
    public async Task B25c_public_receipt_carries_the_amount_refunded()
    {
        var s = Build();
        // S-01: placed publicly so the public receipt below carries the
        // per-order access token (a staff-placed order has none).
        var publicPlaced = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode, OrdersSeed.PublicRequest(s, "b25c-receipt"));
        Assert.True(publicPlaced.IsSuccess, publicPlaced.Failure?.Code);
        var page = await s.Service.ListOrdersAsync(
            new OrderListQuery(Search: publicPlaced.Value!.OrderNumber));
        var placed = (await s.Service.GetOrderAsync(Assert.Single(page.Items).Id)).Value!;

        var paid = await s.Service.RecordPaymentAsync(placed.Id,
            new RecordOrderPaymentRequest(placed.Total, OrderPaymentMethod.Cash, "b25c-pay"));
        Assert.True(paid.IsSuccess, paid.Failure?.Code);
        var refunded = await s.Service.RefundPaymentAsync(placed.Id,
            new RefundOrderPaymentRequest(200m, OrderPaymentMethod.Cash, "b25c-refund"));
        Assert.True(refunded.IsSuccess, refunded.Failure?.Code);

        var receipt = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, placed.OrderNumber, "03007654321", publicPlaced.Value.AccessToken);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        Assert.Equal(200m, receipt.Value!.AmountRefunded);
        Assert.Equal(placed.Total, receipt.Value.AmountPaid);
        Assert.Equal(200m, receipt.Value.OutstandingAmount);
    }

    // ------------------------------------------------------------------ B-21(a)

    [Fact]
    public async Task B21a_erasure_anonymises_customer_fields_and_preserves_the_money()
    {
        var s = Build();
        var placed = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "b21-erase", orderType: OrderType.Delivery) with
            {
                DeliveryAddress = "House 1, Street 2",
                DeliveryInstructions = "Ring the bell",
                Notes = "Call on arrival"
            });
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        // D-149: delivery cash is collected through the COD path.
        await OrdersSeed.CollectCodAsync(s, placed.Value!);

        // Without the explicit irreversible confirmation, nothing happens.
        var unconfirmed = await s.Service.EraseTenantCustomerDataAsync(
            new EraseTenantCustomerDataRequest(s.TenantId, ConfirmIrreversible: false));
        Assert.False(unconfirmed.IsSuccess);
        Assert.Equal("orders.validation", unconfirmed.Failure!.Code);

        var erased = await s.Service.EraseTenantCustomerDataAsync(
            new EraseTenantCustomerDataRequest(s.TenantId, ConfirmIrreversible: true, Reason: "Owner request"));
        Assert.True(erased.IsSuccess, erased.Failure?.Code);
        Assert.Equal(1, erased.Value!.OrdersAnonymised);

        var after = await s.Service.GetOrderAsync(placed.Value.Id);
        Assert.True(after.IsSuccess);
        Assert.Equal(OrderService.ErasedCustomerName, after.Value!.CustomerName);
        Assert.Equal(string.Empty, after.Value.CustomerPhone);
        Assert.Null(after.Value.DeliveryAddress);
        Assert.Null(after.Value.DeliveryInstructions);
        Assert.Null(after.Value.Notes);
        // Financial records are preserved exactly.
        Assert.Equal(placed.Value.Total, after.Value.Total);
        Assert.Equal(placed.Value.Subtotal, after.Value.Subtotal);
        Assert.Equal(placed.Value.Total, after.Value.AmountPaid);
        Assert.Equal(0m, after.Value.AmountRefunded);

        // The erasure is audited, in the module's own log.
        var log = await _db.DataErasureLogs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(s.TenantId, log.TenantId);
        Assert.Equal(1, log.OrdersAnonymised);
        Assert.Equal(_actor, log.ActorUserId);
        Assert.Equal("Owner request", log.Reason);

        // A second erasure is a no-op over already-erased rows.
        var again = await s.Service.EraseTenantCustomerDataAsync(
            new EraseTenantCustomerDataRequest(s.TenantId, ConfirmIrreversible: true, Reason: "Owner request"));
        Assert.True(again.IsSuccess, again.Failure?.Code);
        Assert.Equal(0, again.Value!.OrdersAnonymised);
    }

    [Fact]
    public async Task B21a_erasure_requires_the_platform_permission()
    {
        var s = Build();
        var placed = await OrdersSeed.CreatePendingAsync(s, "b21-gate");

        // A caller with every tenant permission but NOT the platform erasure
        // permission is refused — the tenant plane cannot erase.
        var tenantOnly = new FakeOrdersPermissionChecker(allowAll: false,
            OrdersPermissionNames.View, OrdersPermissionNames.Create, OrdersPermissionNames.Update);
        tenantOnly.PlatformAllowed.Clear();
        var gated = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, tenantOnly, _tenantStatus);

        var result = await gated.EraseTenantCustomerDataAsync(
            new EraseTenantCustomerDataRequest(s.TenantId, ConfirmIrreversible: true, Reason: "Owner request"));
        Assert.False(result.IsSuccess);
        Assert.Equal("orders.forbidden", result.Failure!.Code);

        var after = await s.Service.GetOrderAsync(placed.Id);
        Assert.Equal("Walk-in Customer", after.Value!.CustomerName);
    }
}
