using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Payment intent (D-125, B-07), the default-branch route (B-10) and the
/// staff WhatsApp contact (B-11):
///  - a stated intent is validated against the branch's payment-method
///    toggles (read through the ordering-settings port): a disabled method
///    answers orders.payment_method_not_eligible and creates NOTHING, on
///    both the staff and public planes; an enabled intent is snapshotted
///    onto the order and projected on the detail and both receipts; an
///    absent intent is pre-B-07 behaviour except delivery, where it means COD and the branch COD toggle still applies. Intent never moves
///    PaymentStatus — the order still starts Unpaid.
///  - POST-the-main-branch placement (the service leg behind
///    POST /s/{slug}/orders) delegates to the identical funnel; a store
///    whose only branch is not main answers the generic refusal.
///  - the staff detail carries the wa.me click-to-chat URL for the
///    order's customer, prefilled with order number + status.
/// </summary>
public sealed class OrdersPaymentIntentTests : IDisposable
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

    public OrdersPaymentIntentTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings);

    // ------------------------------------------------------------------ B-07

    [Fact]
    public async Task A_staff_order_with_an_enabled_intent_snapshots_it_and_stays_unpaid()
    {
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "intent-1") with { PaymentIntent = OrderPaymentIntent.CashAtCounter });

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(OrderPaymentIntent.CashAtCounter, result.Value!.PaymentIntent);
        // Intent is not payment: confirmation still happens staff-side.
        Assert.Equal(PaymentStatus.Unpaid, result.Value.PaymentStatus);
    }

    [Fact]
    public async Task A_staff_order_with_a_disabled_intent_is_refused_and_creates_nothing()
    {
        var s = Build();
        _settings.CashAtCounterEnabled = false;

        var result = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "intent-2") with { PaymentIntent = OrderPaymentIntent.CashAtCounter });

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.payment_method_not_eligible", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
        Assert.Equal(0, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task Each_disabled_method_refuses_only_its_own_intent()
    {
        var s = Build();
        // D-149: manual transfer is always refused for new placement.
        var refused = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "intent-3a") with { PaymentIntent = OrderPaymentIntent.ManualTransfer });
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.payment_method_not_eligible", refused.Failure!.Code);

        var accepted = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "intent-3b") with { PaymentIntent = OrderPaymentIntent.CashAtCounter });
        Assert.True(accepted.IsSuccess, accepted.Failure?.Code);
        Assert.Equal(OrderPaymentIntent.CashAtCounter, accepted.Value!.PaymentIntent);
    }

    [Fact]
    public async Task An_absent_intent_is_never_refused_even_with_every_method_off()
    {
        var s = Build();
        _settings.CashAtCounterEnabled = false;
        _settings.CashOnDeliveryEnabled = false;

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "intent-4"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Null(result.Value!.PaymentIntent); // today's behaviour, exactly
    }

    [Fact]
    public async Task A_delivery_order_with_absent_intent_is_refused_when_cod_is_off()
    {
        // Delivery always creates a COD row and gates completion on
        // collection, so absent intent cannot bypass the branch COD toggle.
        var s = Build();
        _settings.CashOnDeliveryEnabled = false;

        var result = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "intent-4b") with
            {
                OrderType = OrderType.Delivery,
                DeliveryAddress = "House 1, Street 2",
                PaymentIntent = null,
            });

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.payment_method_not_eligible", result.Failure!.Code);
        Assert.Equal(0, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task A_public_order_with_a_disabled_intent_is_refused_with_the_specific_code()
    {
        var s = Build();
        _settings.CashAtCounterEnabled = false;

        var result = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "intent-5") with { PaymentIntent = OrderPaymentIntent.CashAtCounter });

        Assert.False(result.IsSuccess);
        // NOT collapsed to orders.not_found: the branch's accepted methods
        // are customer-facing configuration, not an existence signal.
        Assert.Equal("orders.payment_method_not_eligible", result.Failure!.Code);
        Assert.Equal(0, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task A_public_order_with_an_enabled_intent_places_and_projects_it_on_the_receipts()
    {
        var s = Build();

        var placed = await s.Service.PlacePublicOrderAsync(
            OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "intent-6") with { PaymentIntent = OrderPaymentIntent.CashAtCounter });
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var page = await s.Service.ListOrdersAsync(new OrderListQuery());
        var summary = Assert.Single(page.Items);
        var detail = await s.Service.GetOrderAsync(summary.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        Assert.Equal(OrderPaymentIntent.CashAtCounter, detail.Value!.PaymentIntent);

        var staffReceipt = await s.Service.GetReceiptAsync(summary.Id);
        Assert.True(staffReceipt.IsSuccess, staffReceipt.Failure?.Code);
        Assert.Equal(OrderPaymentIntent.CashAtCounter, staffReceipt.Value!.PaymentIntent);

        var publicReceipt = await s.Service.GetPublicReceiptAsync(
            OrdersSeed.Slug, placed.Value!.OrderNumber, "03007654321", placed.Value.AccessToken);
        Assert.True(publicReceipt.IsSuccess, publicReceipt.Failure?.Code);
        Assert.Equal(OrderPaymentIntent.CashAtCounter, publicReceipt.Value!.PaymentIntent);
    }

    [Fact]
    public async Task Changing_the_intent_under_the_same_idempotency_key_is_a_conflict()
    {
        var s = Build();
        var first = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "intent-7") with { PaymentIntent = OrderPaymentIntent.CashAtCounter });
        Assert.True(first.IsSuccess, first.Failure?.Code);

        var replay = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "intent-7") with { PaymentIntent = OrderPaymentIntent.CashAtCounter });
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(first.Value!.Id, replay.Value!.Id); // a true replay

        var changed = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "intent-7") with { PaymentIntent = OrderPaymentIntent.ManualTransfer });
        Assert.False(changed.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", changed.Failure!.Code);
    }

    [Fact]
    public async Task An_undefined_intent_value_is_a_validation_failure()
    {
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "intent-8") with { PaymentIntent = (OrderPaymentIntent)99 });

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
    }

    // ------------------------------------------------------------------ B-10

    [Fact]
    public async Task Placement_at_the_main_branch_delegates_to_the_same_funnel()
    {
        var s = Build();
        _validator.UnitPrices[s.BurgerItemId] = 790m;

        var result = await s.Service.PlacePublicOrderAtMainBranchAsync(
            OrdersSeed.Slug, OrdersSeed.PublicRequest(s, "main-1", expectedTotal: 1580m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var page = await s.Service.ListOrdersAsync(new OrderListQuery());
        var summary = Assert.Single(page.Items);
        Assert.Equal(result.Value!.OrderNumber, summary.OrderNumber);
        Assert.Equal(s.BranchId, summary.BranchId); // landed on the main branch
        Assert.Equal(1580m, summary.Total);        // priced identically
    }

    [Fact]
    public async Task A_store_without_a_main_branch_answers_the_generic_refusal()
    {
        var s = Build();
        // A second store whose ONLY branch is registered as non-main.
        var tenant2 = Guid.NewGuid();
        var store2 = _stores.AddStore(tenant2, slug: "no-main");
        _lookup.AddStore(tenant2, store2.StoreId, "no-main", "No Main");
        var branch2 = _stores.AddBranch(tenant2, store2.StoreId, "only", "Only Branch", isMain: false);
        _lookup.AddBranch("no-main", branch2.BranchId, "only", "Only Branch", isMain: false);

        var result = await s.Service.PlacePublicOrderAtMainBranchAsync(
            "no-main", OrdersSeed.PublicRequest(s, "main-2"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task An_unknown_slug_on_the_main_branch_route_is_the_same_refusal()
    {
        var s = Build();

        var result = await s.Service.PlacePublicOrderAtMainBranchAsync(
            "no-such-store", OrdersSeed.PublicRequest(s, "main-3"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.not_found", result.Failure!.Code);
    }

    [Fact]
    public async Task Main_branch_route_refuses_when_another_branch_is_also_eligible()
    {
        // FA-RW-08: mandatory city/branch selection must not be bypassable
        // through the short main-branch route in a multi-branch shop.
        var s = Build();
        _lookup.AddBranch(OrdersSeed.Slug, Guid.NewGuid(), "second", "Second Branch", isMain: false);

        var result = await s.Service.PlacePublicOrderAtMainBranchAsync(
            OrdersSeed.Slug, OrdersSeed.PublicRequest(s, "main-multi-1"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.branch_selection_required", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
        var page = await s.Service.ListOrdersAsync(new OrderListQuery());
        Assert.Empty(page.Items); // nothing was placed at a guessed branch
    }

    [Fact]
    public async Task Main_branch_route_ok_when_only_the_main_branch_is_eligible()
    {
        // FA-RW-08: exactly-one-eligible stays allowed — a second branch
        // that is dine-in only does not make a takeaway order ambiguous.
        var s = Build();
        _validator.UnitPrices[s.BurgerItemId] = 790m;
        _lookup.AddBranch(OrdersSeed.Slug, Guid.NewGuid(), "dine-only", "Dine Only",
            isMain: false, dineInEnabled: true, takeawayEnabled: false, deliveryEnabled: false);

        var result = await s.Service.PlacePublicOrderAtMainBranchAsync(
            OrdersSeed.Slug, OrdersSeed.PublicRequest(s, "main-single-eligible-1", expectedTotal: 1580m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var page = await s.Service.ListOrdersAsync(new OrderListQuery());
        Assert.Equal(s.BranchId, Assert.Single(page.Items).BranchId);
    }

    // ------------------------------------------------------------------ B-11

    [Fact]
    public async Task The_staff_detail_carries_a_whatsapp_url_prefilled_with_number_and_status()
    {
        var s = Build();

        var created = await OrdersSeed.CreatePendingAsync(s, "wa-1");

        Assert.NotNull(created.CustomerWhatsAppUrl);
        var url = created.CustomerWhatsAppUrl!;
        // The customer's phone on the order, digits only (wa.me form).
        Assert.StartsWith("https://wa.me/923001234567?text=", url);
        var text = Uri.UnescapeDataString(url.Split("?text=", 2)[1]);
        Assert.Contains(created.OrderNumber, text);
        Assert.Contains(nameof(OrderStatus.PendingConfirmation), text);
    }

    [Fact]
    public async Task The_whatsapp_url_tracks_the_current_status()
    {
        var s = Build();
        var created = await OrdersSeed.CreatePendingAsync(s, "wa-2");

        var confirmed = await OrdersSeed.TransitionAsync(s, created, OrderStatus.Confirmed);

        Assert.NotNull(confirmed.CustomerWhatsAppUrl);
        var text = Uri.UnescapeDataString(confirmed.CustomerWhatsAppUrl!.Split("?text=", 2)[1]);
        Assert.Contains(nameof(OrderStatus.Confirmed), text);
    }
}
