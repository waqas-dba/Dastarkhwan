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
/// Customer management (A-01, D-131 — PRD §7): the materialized
/// customer record keyed by (tenant, normalized phone), upserted in
/// the placement transaction on every channel; delivery-address
/// capture with dedupe and the 10-address auto-capture cap; the staff
/// customer book (list/search/detail/history, notes/preferences,
/// address CRUD); and the B-21 erasure extension that anonymises the
/// two customer tables. All scenarios are driven through the real
/// placement + customer services via OrdersSeed — never seeded rows,
/// except the one legacy unlinked-order row the defensive history leg
/// exists for.
/// </summary>
public sealed class OrdersCustomerTests : IDisposable
{
    private const string Token = "table-token-cust";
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
    private readonly FakeTableContextResolver _tableContexts = new();
    private readonly Guid _tableId = Guid.NewGuid();

    public OrdersCustomerTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings, _membership, _tableContexts);

    private void AdvanceHours(int hours) => _time.Now = _time.Now.AddHours(hours);

    private static CreateStaffOrderRequest Staff(OrdersScenario s, string key,
        string phone = "03001234567", string name = "Walk-in Customer",
        OrderType type = OrderType.Takeaway, string? address = null, string? instructions = null)
        => OrdersSeed.StaffRequest(s, key, orderType: type) with
        {
            CustomerName = name,
            CustomerPhone = phone,
            DeliveryAddress = address,
            DeliveryInstructions = instructions,
        };

    private async Task<OrderDetailDto> PlaceAsync(OrdersScenario s, CreateStaffOrderRequest request)
    {
        var result = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    private async Task<CustomerDetailDto> OnlyCustomerAsync(OrdersScenario s)
    {
        var page = await s.Service.ListCustomersAsync(new CustomerListQuery());
        var item = Assert.Single(page.Items);
        var detail = await s.Service.GetCustomerAsync(item.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        return detail.Value!;
    }

    // -- Placement upsert ---------------------------------------------------

    [Fact]
    public async Task Staff_placement_creates_a_customer_and_links_the_order()
    {
        var s = Build();
        var placed = await PlaceAsync(s, Staff(s, "cust-1"));

        var customer = await OnlyCustomerAsync(s);
        Assert.Equal("+923001234567", customer.NormalizedPhone);
        Assert.Equal("Walk-in Customer", customer.DisplayName);
        Assert.Equal(1, customer.OrderCount);
        Assert.Equal(placed.CreatedAtUtc, customer.FirstOrderAtUtc);
        Assert.Equal(placed.CreatedAtUtc, customer.LastOrderAtUtc);
        Assert.Empty(customer.Addresses);

        var order = await _db.Orders.IgnoreQueryFilters().SingleAsync(x => x.Id == placed.Id);
        Assert.Equal(customer.Id, order.CustomerId);
    }

    [Fact]
    public async Task A_second_order_reuses_the_customer_across_phone_spellings_and_refreshes_the_name()
    {
        var s = Build();
        await PlaceAsync(s, Staff(s, "cust-2a"));
        AdvanceHours(2);
        var second = await PlaceAsync(s, Staff(s, "cust-2b", phone: "923001234567", name: "Ahmad Raza"));

        var customer = await OnlyCustomerAsync(s);
        Assert.Equal(2, customer.OrderCount);
        Assert.Equal("Ahmad Raza", customer.DisplayName);
        Assert.Equal(second.CreatedAtUtc, customer.LastOrderAtUtc);
        Assert.True(customer.FirstOrderAtUtc < customer.LastOrderAtUtc);
        var order = await _db.Orders.IgnoreQueryFilters().SingleAsync(x => x.Id == second.Id);
        Assert.Equal(customer.Id, order.CustomerId);
    }

    [Fact]
    public async Task Public_placement_upserts_identically()
    {
        var s = Build();
        var placed = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "cust-3"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var customer = await OnlyCustomerAsync(s);
        Assert.Equal("+923007654321", customer.NormalizedPhone);
        Assert.Equal("Guest Customer", customer.DisplayName);
        Assert.Equal(1, customer.OrderCount);
    }

    [Fact]
    public async Task A_qr_session_order_upserts_from_the_request_phone()
    {
        var s = Build();
        var session = await s.Service.OpenTableSessionAsync(new OpenTableSessionRequest(
            s.BranchId, _tableId, CustomerName: "Family", CustomerPhone: "03001112223"));
        Assert.True(session.IsSuccess, session.Failure?.Code);
        _tableContexts.AddTable(Token, s.TenantId, s.StoreId, s.BranchId, _tableId);

        var placed = await s.Service.PlacePublicDineInOrderAsync(new PublicDineInOrderRequest(Token,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Guest", CustomerPhone: "03007654321",
            IdempotencyKey: "cust-4----------", ExpectedTotal: 500m));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        var customer = await OnlyCustomerAsync(s);
        Assert.Equal("+923007654321", customer.NormalizedPhone);
        Assert.Equal(1, customer.OrderCount);
    }

    [Fact]
    public async Task An_idempotent_replay_does_not_double_count_or_duplicate_the_address()
    {
        var s = Build();
        var request = Staff(s, "cust-5", type: OrderType.Delivery,
            address: "House 1, Street 2", instructions: "Ring the bell");
        var first = await PlaceAsync(s, request);
        var replay = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(first.Id, replay.Value!.Id);

        var customer = await OnlyCustomerAsync(s);
        Assert.Equal(1, customer.OrderCount);
        Assert.Single(customer.Addresses);
    }

    // -- Address capture ------------------------------------------------------

    [Fact]
    public async Task Delivery_captures_the_address_and_a_repeat_refreshes_instead_of_duplicating()
    {
        var s = Build();
        await PlaceAsync(s, Staff(s, "cust-6a", type: OrderType.Delivery,
            address: "House 1, Street 2", instructions: "Ring the bell"));
        AdvanceHours(3);
        var second = await PlaceAsync(s, Staff(s, "cust-6b", type: OrderType.Delivery,
            address: "  house 1, street 2 ", instructions: "Knock twice"));

        var customer = await OnlyCustomerAsync(s);
        var address = Assert.Single(customer.Addresses);
        Assert.True(address.IsDefault);
        Assert.Equal("House 1, Street 2", address.AddressText);
        Assert.Equal("Knock twice", address.DeliveryInstructions);
        Assert.Equal(second.CreatedAtUtc, address.LastUsedAtUtc);
    }

    [Fact]
    public async Task Takeaway_captures_no_address_even_when_the_request_carries_one()
    {
        var s = Build();
        await PlaceAsync(s, Staff(s, "cust-7", type: OrderType.Takeaway,
            address: "House 9, Nowhere Road", instructions: "Ignore me"));

        var customer = await OnlyCustomerAsync(s);
        Assert.Empty(customer.Addresses);
    }

    [Fact]
    public async Task Auto_capture_stops_at_ten_addresses_and_the_orders_still_succeed()
    {
        var s = Build();
        for (var i = 1; i <= 11; i++)
            await PlaceAsync(s, Staff(s, $"cust-8-{i}", type: OrderType.Delivery,
                address: $"House {i}, Street {i}"));

        var customer = await OnlyCustomerAsync(s);
        Assert.Equal(11, customer.OrderCount);
        Assert.Equal(10, customer.Addresses.Count);
        Assert.Single(customer.Addresses, a => a.IsDefault);
    }

    // -- Reads ----------------------------------------------------------------

    [Fact]
    public async Task Detail_orders_addresses_default_first_and_history_includes_the_unlinked_legacy_leg()
    {
        var s = Build();
        var first = await PlaceAsync(s, Staff(s, "cust-9a", type: OrderType.Delivery,
            address: "House 1, Street 2"));
        AdvanceHours(1);
        await PlaceAsync(s, Staff(s, "cust-9b", type: OrderType.Delivery,
            address: "Flat 4, Block C"));
        var customer = await OnlyCustomerAsync(s);
        // Make the second address the default through the staff book.
        var second = customer.Addresses.Single(a => a.AddressText == "Flat 4, Block C");
        var updated = await s.Service.UpdateCustomerAddressAsync(customer.Id, second.Id,
            new SaveCustomerAddressRequest(second.AddressText, second.DeliveryInstructions, IsDefault: true,
                ExpectedConcurrencyStamp: second.ConcurrencyStamp));
        Assert.True(updated.IsSuccess, updated.Failure?.Code);
        Assert.Equal(second.Id, updated.Value!.Addresses[0].Id);
        Assert.True(updated.Value.Addresses[0].IsDefault);

        // The legacy leg: an unlinked order row for the same phone (the
        // pre-A-01 shape the backfill could not link) — seed-level setup
        // for this case only, per the design.
        _db.Orders.Add(new Order
        {
            Id = Guid.NewGuid(), TenantId = s.TenantId, StoreId = s.StoreId, BranchId = s.BranchId,
            OrderNumber = "DK-main-20200101-0001", Channel = OrderChannel.Staff, OrderType = OrderType.Takeaway,
            OrderStatus = OrderStatus.Completed, PaymentStatus = PaymentStatus.Paid,
            CustomerName = "Walk-in Customer", CustomerPhone = "+923001234567",
            Subtotal = 100m, Total = 100m, Currency = "PKR", AmountPaid = 100m,
            IdempotencyKey = "legacy-1", IdempotencyFingerprint = "legacy",
            ConcurrencyStamp = Guid.NewGuid(), CreatedAtUtc = first.CreatedAtUtc.AddDays(-30),
        });
        await _db.SaveChangesAsync();

        var history = await s.Service.ListCustomerOrdersAsync(customer.Id, page: 1, pageSize: 20);
        Assert.Equal(3, history.TotalCount);
        Assert.Contains(history.Items, o => o.OrderNumber == "DK-main-20200101-0001");
    }

    [Fact]
    public async Task List_search_matches_phone_spellings_partial_digits_and_name_and_orders_by_recency()
    {
        var s = Build();
        await PlaceAsync(s, Staff(s, "cust-10a", name: "Ahmad Raza"));
        AdvanceHours(1);
        await PlaceAsync(s, Staff(s, "cust-10b", phone: "03007654321", name: "Bilal Khan"));

        var byFullPhone = await s.Service.ListCustomersAsync(new CustomerListQuery(Search: "+923001234567"));
        Assert.Equal("Ahmad Raza", Assert.Single(byFullPhone.Items).DisplayName);

        var byLocalSpelling = await s.Service.ListCustomersAsync(new CustomerListQuery(Search: "03001234567"));
        Assert.Equal("Ahmad Raza", Assert.Single(byLocalSpelling.Items).DisplayName);

        var byPartialDigits = await s.Service.ListCustomersAsync(new CustomerListQuery(Search: "0300123"));
        Assert.Equal("Ahmad Raza", Assert.Single(byPartialDigits.Items).DisplayName);

        var byName = await s.Service.ListCustomersAsync(new CustomerListQuery(Search: "raza"));
        Assert.Equal("Ahmad Raza", Assert.Single(byName.Items).DisplayName);

        // Recency: Bilal ordered last, so he leads the unfiltered list.
        var all = await s.Service.ListCustomersAsync(new CustomerListQuery());
        Assert.Equal(new[] { "Bilal Khan", "Ahmad Raza" }, all.Items.Select(x => x.DisplayName).ToArray());

        // Page-size clamp [1, 100].
        var clamped = await s.Service.ListCustomersAsync(new CustomerListQuery(PageSize: 500));
        Assert.Equal(100, clamped.PageSize);
    }

    // -- Staff writes -----------------------------------------------------------

    [Fact]
    public async Task Update_notes_and_preferences_enforces_length_and_concurrency()
    {
        var s = Build();
        await PlaceAsync(s, Staff(s, "cust-11"));
        var customer = await OnlyCustomerAsync(s);

        var updated = await s.Service.UpdateCustomerAsync(customer.Id,
            new UpdateCustomerRequest("Regular; pays cash", "Less spicy",
                ExpectedConcurrencyStamp: customer.ConcurrencyStamp));
        Assert.True(updated.IsSuccess, updated.Failure?.Code);
        Assert.Equal("Regular; pays cash", updated.Value!.Notes);
        Assert.Equal("Less spicy", updated.Value.Preferences);
        Assert.NotEqual(customer.ConcurrencyStamp, updated.Value.ConcurrencyStamp);

        var stale = await s.Service.UpdateCustomerAsync(customer.Id,
            new UpdateCustomerRequest("Other", null, ExpectedConcurrencyStamp: customer.ConcurrencyStamp));
        Assert.False(stale.IsSuccess);
        Assert.Equal("orders.concurrency_conflict", stale.Failure!.Code);
        Assert.Equal(409, stale.Failure.HttpStatus);

        var overLength = await s.Service.UpdateCustomerAsync(customer.Id,
            new UpdateCustomerRequest(new string('x', 1001), null));
        Assert.False(overLength.IsSuccess);
        Assert.Equal("orders.validation", overLength.Failure!.Code);

        // Null clears the field.
        var cleared = await s.Service.UpdateCustomerAsync(customer.Id,
            new UpdateCustomerRequest(null, null,
                ExpectedConcurrencyStamp: updated.Value.ConcurrencyStamp));
        Assert.True(cleared.IsSuccess, cleared.Failure?.Code);
        Assert.Null(cleared.Value!.Notes);
        Assert.Null(cleared.Value.Preferences);
    }

    [Fact]
    public async Task Address_crud_enforces_duplicate_default_exclusivity_and_no_promotion_on_delete()
    {
        var s = Build();
        await PlaceAsync(s, Staff(s, "cust-12"));
        var customer = await OnlyCustomerAsync(s);

        var first = await s.Service.AddCustomerAddressAsync(customer.Id,
            new SaveCustomerAddressRequest("House 1, Street 2", "Ring the bell", IsDefault: true));
        Assert.True(first.IsSuccess, first.Failure?.Code);
        var second = await s.Service.AddCustomerAddressAsync(customer.Id,
            new SaveCustomerAddressRequest("Flat 4, Block C", null, IsDefault: true));
        Assert.True(second.IsSuccess, second.Failure?.Code);
        // Exactly one default after each set-default operation.
        Assert.Single(second.Value!.Addresses, a => a.IsDefault);
        Assert.Equal("Flat 4, Block C", second.Value.Addresses.Single(a => a.IsDefault).AddressText);

        var duplicate = await s.Service.AddCustomerAddressAsync(customer.Id,
            new SaveCustomerAddressRequest("  house 1, street 2"));
        Assert.False(duplicate.IsSuccess);
        Assert.Equal("orders.validation", duplicate.Failure!.Code);

        var firstAddress = second.Value.Addresses.Single(a => a.AddressText == "House 1, Street 2");
        var edited = await s.Service.UpdateCustomerAddressAsync(customer.Id, firstAddress.Id,
            new SaveCustomerAddressRequest("House 1, Street 2 (renovated)", "Use the side gate",
                ExpectedConcurrencyStamp: firstAddress.ConcurrencyStamp));
        Assert.True(edited.IsSuccess, edited.Failure?.Code);
        Assert.Contains(edited.Value!.Addresses, a => a.AddressText == "House 1, Street 2 (renovated)");

        // Deleting the default promotes NO other address.
        var defaultAddress = edited.Value.Addresses.Single(a => a.IsDefault);
        var afterDelete = await s.Service.DeleteCustomerAddressAsync(customer.Id, defaultAddress.Id);
        Assert.True(afterDelete.IsSuccess, afterDelete.Failure?.Code);
        Assert.Single(afterDelete.Value!.Addresses);
        Assert.DoesNotContain(afterDelete.Value.Addresses, a => a.IsDefault);

        // An address id that is not this customer's is orders.not_found.
        var wrong = await s.Service.DeleteCustomerAddressAsync(customer.Id, Guid.NewGuid());
        Assert.False(wrong.IsSuccess);
        Assert.Equal("orders.not_found", wrong.Failure!.Code);
    }

    [Fact]
    public async Task Staff_address_adds_are_not_subject_to_the_auto_capture_cap()
    {
        var s = Build();
        for (var i = 1; i <= 10; i++)
            await PlaceAsync(s, Staff(s, $"cust-13-{i}", type: OrderType.Delivery,
                address: $"House {i}, Street {i}"));
        var customer = await OnlyCustomerAsync(s);
        Assert.Equal(10, customer.Addresses.Count);

        var added = await s.Service.AddCustomerAddressAsync(customer.Id,
            new SaveCustomerAddressRequest("Office 7, Business Tower"));
        Assert.True(added.IsSuccess, added.Failure?.Code);
        Assert.Equal(11, added.Value!.Addresses.Count);
    }

    // -- Isolation, permissions, suspension -------------------------------------

    [Fact]
    public async Task A_foreign_tenants_customer_is_not_found_on_every_surface()
    {
        var s = Build();
        await PlaceAsync(s, Staff(s, "cust-14"));
        var customer = await OnlyCustomerAsync(s);

        // Re-point the ambient tenant: the same service now speaks for
        // another tenant, and the fail-closed filter hides the record.
        _tenant.Id = Guid.NewGuid();
        try
        {
            var detail = await s.Service.GetCustomerAsync(customer.Id);
            Assert.False(detail.IsSuccess);
            Assert.Equal("orders.not_found", detail.Failure!.Code);

            var update = await s.Service.UpdateCustomerAsync(customer.Id,
                new UpdateCustomerRequest("Nope", null));
            Assert.False(update.IsSuccess);
            Assert.Equal("orders.not_found", update.Failure!.Code);

            var add = await s.Service.AddCustomerAddressAsync(customer.Id,
                new SaveCustomerAddressRequest("Somewhere"));
            Assert.False(add.IsSuccess);
            Assert.Equal("orders.not_found", add.Failure!.Code);

            var list = await s.Service.ListCustomersAsync(new CustomerListQuery());
            Assert.Empty(list.Items);
            var history = await s.Service.ListCustomerOrdersAsync(customer.Id, page: 1, pageSize: 20);
            Assert.Empty(history.Items);
        }
        finally { _tenant.Id = s.TenantId; }
    }

    [Fact]
    public async Task Permission_guards_fail_closed()
    {
        var s = Build();
        await PlaceAsync(s, Staff(s, "cust-15"));
        var customer = await OnlyCustomerAsync(s);

        var denied = new FakeOrdersPermissionChecker(allowAll: false);
        var gated = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, denied, _tenantStatus);

        var detail = await gated.GetCustomerAsync(customer.Id);
        Assert.False(detail.IsSuccess);
        Assert.Equal("orders.forbidden", detail.Failure!.Code);

        var list = await gated.ListCustomersAsync(new CustomerListQuery());
        Assert.Empty(list.Items);
        Assert.Equal(0, list.TotalCount);

        var update = await gated.UpdateCustomerAsync(customer.Id, new UpdateCustomerRequest("Nope", null));
        Assert.False(update.IsSuccess);
        Assert.Equal("orders.forbidden", update.Failure!.Code);

        var add = await gated.AddCustomerAddressAsync(customer.Id,
            new SaveCustomerAddressRequest("Somewhere"));
        Assert.False(add.IsSuccess);
        Assert.Equal("orders.forbidden", add.Failure!.Code);
    }

    [Fact]
    public async Task Customers_and_reports_require_billing_or_members_read_beside_orders_view()
    {
        // 02 §4.8 gate, enforced server-side: orders.view alone (every
        // stock role) is not enough. Waiter/Kitchen shapes are denied
        // the customer book, its writes and the sales reports; Cashier
        // passes via billing.view, Manager via tenants.members.read.
        var s = Build();
        await PlaceAsync(s, Staff(s, "cust-gate"));
        var customer = await OnlyCustomerAsync(s);
        var from = _time.Now.UtcDateTime.AddDays(-1);
        var to = _time.Now.UtcDateTime.AddDays(1);

        OrderService As(params string[] permissions) => OrdersSeed.Service(
            _db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader,
            new FakeOrdersPermissionChecker(allowAll: false, permissions), _tenantStatus);

        var waiter = As("orders.view", "orders.create", "orders.update", "payments.confirm");
        var kitchen = As("orders.view", "kitchen.view", "kitchen.update");
        foreach (var denied in new[] { waiter, kitchen })
        {
            Assert.Empty((await denied.ListCustomersAsync(new CustomerListQuery())).Items);
            var detail = await denied.GetCustomerAsync(customer.Id);
            Assert.False(detail.IsSuccess);
            Assert.Equal("orders.forbidden", detail.Failure!.Code);
            Assert.Empty((await denied.ListCustomerOrdersAsync(customer.Id, 1, 20)).Items);
            Assert.False((await denied.GetOrderSummaryAsync(from, to)).IsSuccess);
            Assert.False((await denied.GetDailySalesAsync(from, to)).IsSuccess);
            Assert.False((await denied.GetBranchComparisonAsync(from, to)).IsSuccess);
            Assert.False((await denied.GetPaymentMethodTotalsAsync(from, to)).IsSuccess);
            Assert.False((await denied.GetTopProductsAsync(from, to)).IsSuccess);
            Assert.False((await denied.GetStaffActivityAsync(from, to)).IsSuccess);
        }
        // Waiter holds orders.update but still cannot edit the book.
        var waiterEdit = await waiter.UpdateCustomerAsync(
            customer.Id, new UpdateCustomerRequest("Nope", null));
        Assert.False(waiterEdit.IsSuccess);
        Assert.Equal("orders.forbidden", waiterEdit.Failure!.Code);

        var cashier = As("orders.view", "orders.create", "payments.confirm", "billing.view");
        Assert.Single((await cashier.ListCustomersAsync(new CustomerListQuery())).Items);
        Assert.True((await cashier.GetCustomerAsync(customer.Id)).IsSuccess);
        Assert.True((await cashier.GetOrderSummaryAsync(from, to)).IsSuccess);
        Assert.True((await cashier.GetDailySalesAsync(from, to)).IsSuccess);

        var manager = As("orders.view", "orders.update", "tenants.members.read");
        Assert.Single((await manager.ListCustomersAsync(new CustomerListQuery())).Items);
        Assert.True((await manager.GetOrderSummaryAsync(from, to)).IsSuccess);
        Assert.True((await manager.UpdateCustomerAsync(
            customer.Id, new UpdateCustomerRequest("Renamed Customer", null))).IsSuccess);
    }

    [Fact]
    public async Task A_suspended_tenants_customer_writes_fail_closed()
    {
        var s = Build();
        await PlaceAsync(s, Staff(s, "cust-16"));
        var customer = await OnlyCustomerAsync(s);
        _tenantStatus.NonActive.Add(s.TenantId);

        var update = await s.Service.UpdateCustomerAsync(customer.Id,
            new UpdateCustomerRequest("Nope", null));
        Assert.False(update.IsSuccess);
        Assert.Equal("orders.tenant_suspended", update.Failure!.Code);

        var add = await s.Service.AddCustomerAddressAsync(customer.Id,
            new SaveCustomerAddressRequest("Somewhere"));
        Assert.False(add.IsSuccess);
        Assert.Equal("orders.tenant_suspended", add.Failure!.Code);
    }

    // -- B-21 erasure extension (D-131) -------------------------------------------

    [Fact]
    public async Task Erasure_anonymises_the_customer_record_and_its_addresses()
    {
        var s = Build();
        await PlaceAsync(s, Staff(s, "cust-17", type: OrderType.Delivery,
            address: "House 1, Street 2", instructions: "Ring the bell"));
        var customer = await OnlyCustomerAsync(s);
        var noted = await s.Service.UpdateCustomerAsync(customer.Id,
            new UpdateCustomerRequest("Owes 500 from last month", "Less spicy",
                ExpectedConcurrencyStamp: customer.ConcurrencyStamp));
        Assert.True(noted.IsSuccess, noted.Failure?.Code);

        var erased = await s.Service.EraseTenantCustomerDataAsync(
            new EraseTenantCustomerDataRequest(s.TenantId, ConfirmIrreversible: true, Reason: "Owner request"));
        Assert.True(erased.IsSuccess, erased.Failure?.Code);

        var after = await _db.Customers.IgnoreQueryFilters().SingleAsync(x => x.Id == customer.Id);
        Assert.Equal(OrderService.ErasedCustomerName, after.DisplayName);
        Assert.StartsWith("erased-", after.NormalizedPhone);
        Assert.NotEqual("+923001234567", after.NormalizedPhone);
        Assert.Null(after.Notes);
        Assert.Null(after.Preferences);
        // Operational facts stay, like the order money under B-21.
        Assert.Equal(1, after.OrderCount);

        var address = await _db.CustomerAddresses.SingleAsync(x => x.CustomerId == customer.Id);
        Assert.Equal(OrderService.ErasedAddressText, address.AddressText);
        Assert.Null(address.DeliveryInstructions);

        // A second erasure recognises the rows and leaves them as-is.
        var again = await s.Service.EraseTenantCustomerDataAsync(
            new EraseTenantCustomerDataRequest(s.TenantId, ConfirmIrreversible: true, Reason: "Owner request"));
        Assert.True(again.IsSuccess, again.Failure?.Code);
        var still = await _db.Customers.IgnoreQueryFilters().SingleAsync(x => x.Id == customer.Id);
        Assert.Equal(after.NormalizedPhone, still.NormalizedPhone);
    }

    [Fact]
    public async Task Erasure_of_two_customers_keeps_distinct_phone_placeholders()
    {
        // The single-row fact above cannot pin WHY the placeholders never
        // collide on the unique (TenantId, NormalizedPhone) index: each
        // placeholder is prefixed by the row's OWN Guid. Two customers in
        // the same tenant must come out with two DIFFERENT placeholders.
        var s = Build();
        await PlaceAsync(s, Staff(s, "cust-18a"));
        await PlaceAsync(s, Staff(s, "cust-18b", phone: "03007654321", name: "Second Customer"));

        var erased = await s.Service.EraseTenantCustomerDataAsync(
            new EraseTenantCustomerDataRequest(s.TenantId, ConfirmIrreversible: true, Reason: "Owner request"));
        Assert.True(erased.IsSuccess, erased.Failure?.Code);

        var rows = await _db.Customers.IgnoreQueryFilters()
            .Where(x => x.TenantId == s.TenantId).OrderBy(x => x.Id).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.StartsWith("erased-", row.NormalizedPhone));
        Assert.NotEqual(rows[0].NormalizedPhone, rows[1].NormalizedPhone);
        Assert.All(rows, row => Assert.Equal(
            "erased-" + row.Id.ToString("N")[..12], row.NormalizedPhone));
    }
}
