using CoreKit.Catalog.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Staff-plane creation (design §16 creation matrix): a valid order is priced
/// ONLY by the Catalog validator's result composed with Store's channel
/// eligibility; every validator failure code passes through verbatim; a branch
/// the caller does not own and a channel the branch is not eligible for both
/// fail closed before anything is written. On the same provider-selectable
/// harness as the Catalog suite (D-062): SQLite in-memory by default, a
/// per-test PostgreSQL scratch database when ConnectionStrings__Default is
/// configured. COMPILE-VERIFIED ONLY in the authoring sandbox — the first
/// executed verdict is CI.
/// </summary>
public sealed class OrdersCreationTests : IDisposable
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

    public OrdersCreationTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus);

    [Fact]
    public async Task A_valid_staff_order_is_created_priced_only_by_the_validator()
    {
        var s = Build();
        _validator.UnitPrices[s.BurgerItemId] = 790m;

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "staff-1"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var order = result.Value!;
        Assert.False(string.IsNullOrWhiteSpace(order.OrderNumber));
        Assert.Equal(OrderChannel.Staff, order.Channel);
        Assert.Equal(OrderType.Takeaway, order.OrderType);
        Assert.Equal(OrderStatus.PendingConfirmation, order.Status);
        Assert.Equal(PaymentStatus.Unpaid, order.PaymentStatus);
        Assert.Equal(s.BranchId, order.BranchId);
        // Totals come only from the validator: 790 × 2, no delivery charge on takeaway.
        Assert.Equal(1580m, order.Subtotal);
        Assert.Equal(0m, order.DeliveryCharge);
        Assert.Equal(1580m, order.Total);
        Assert.Equal("PKR", order.Currency);
        Assert.Equal(0m, order.AmountPaid);
        var line = Assert.Single(order.Items);
        Assert.Equal(790m, line.UnitPrice);
        Assert.Equal(2, line.Quantity);
        Assert.Equal(1580m, line.LineTotal);
    }

    [Fact]
    public async Task A_whatsapp_channel_staff_order_composes_the_whatsapp_legs()
    {
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "wa-1", channel: OrderChannel.WhatsApp));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(OrderChannel.WhatsApp, result.Value!.Channel);
        // Provenance maps onto the fulfilment-channel applicability enums at
        // placement (design §8): WhatsApp → WhatsAppOrdering on BOTH seams.
        Assert.Equal(CatalogChannel.WhatsAppOrdering, Assert.Single(_validator.Requests).Channel);
        Assert.Equal(BranchChannel.WhatsAppOrdering, Assert.Single(_availability.EligibilityCalls).Channel);
    }

    [Fact]
    public async Task A_validator_failure_for_an_unknown_product_passes_through_and_creates_nothing()
    {
        var s = Build();
        _validator.FailureCode = "catalog.item_not_found";

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "bad-product"));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.item_not_found", result.Failure!.Code);
        Assert.Equal(0, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task An_unavailable_item_fails_with_the_validators_code()
    {
        var s = Build();
        _validator.FailureCode = "catalog.item_unavailable";

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "unavailable"));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.item_unavailable", result.Failure!.Code);
    }

    [Fact]
    public async Task An_invalid_variant_fails_with_the_validators_code()
    {
        var s = Build();
        _validator.FailureCode = "catalog.variant_invalid";

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "bad-variant"));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.variant_invalid", result.Failure!.Code);
    }

    [Fact]
    public async Task An_invalid_modifier_fails_with_the_validators_code()
    {
        var s = Build();
        _validator.FailureCode = "catalog.modifier_invalid";

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "bad-modifier"));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.modifier_invalid", result.Failure!.Code);
    }

    [Fact]
    public async Task An_invalid_quantity_fails_with_the_validators_code()
    {
        var s = Build();
        _validator.FailureCode = "catalog.invalid_quantity";

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "bad-qty", quantity: 0));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.invalid_quantity", result.Failure!.Code);
    }

    [Fact]
    public async Task A_branch_the_caller_does_not_own_fails_closed()
    {
        var s = Build();
        var request = OrdersSeed.StaffRequest(s, "foreign-branch") with { BranchId = Guid.NewGuid() };

        var result = await s.Service.CreateStaffOrderAsync(request);

        Assert.False(result.IsSuccess);
        Assert.Equal(0, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }

    [Fact]
    public async Task A_channel_the_branch_is_not_eligible_for_is_rejected()
    {
        var s = Build();
        _availability.Eligible = false;

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "not-eligible"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.channel_not_in_plan", result.Failure!.Code);
        Assert.Equal(0, (await s.Service.ListOrdersAsync(new OrderListQuery())).TotalCount);
    }
    [Fact]
    public async Task E09_closed_only_staff_refusal_names_closed_and_opening()
    {
        var s = Build();
        _availability.Open = false;
        _availability.NextOpeningUtc = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc); // 17:00 PKT

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "closed-only"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.branch_closed", result.Failure!.Code);
        Assert.Contains("closed now", result.Failure.Message);
        Assert.Contains("5:00 pm", result.Failure.Message); // branch time, not UTC
    }

    [Fact]
    public async Task E09_switched_off_staff_refusal_names_the_channel()
    {
        var s = Build();
        _availability.Configured = false;

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "switched-off"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.channel_switched_off", result.Failure!.Code);
        Assert.Contains("switched off", result.Failure.Message);
    }

    [Fact]
    public async Task E09_not_in_plan_staff_refusal_names_the_plan()
    {
        var s = Build();
        _availability.Entitled = false;

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "not-in-plan"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.channel_not_in_plan", result.Failure!.Code);
        Assert.Contains("not in your plan", result.Failure.Message);
    }
}
