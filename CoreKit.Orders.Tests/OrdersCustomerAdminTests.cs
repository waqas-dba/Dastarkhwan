using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>MVP-09: customer duplicate handling — merge, phone correction,
/// delete (unlink), per-customer erase/export, and honest order counts
/// that exclude cancelled/rejected orders.</summary>
public sealed class OrdersCustomerAdminTests : IDisposable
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
    private readonly FakeTableContextResolver _tableContexts = new();

    public OrdersCustomerAdminTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings, _membership, _tableContexts);

    private static CreateStaffOrderRequest Staff(OrdersScenario s, string key,
        string phone, string name = "Ahmad Raza")
        => OrdersSeed.StaffRequest(s, key) with { CustomerName = name, CustomerPhone = phone };

    private async Task<OrderDetailDto> PlaceAsync(OrdersScenario s, string key, string phone, string name = "Ahmad Raza")
    {
        var result = await s.Service.CreateStaffOrderAsync(Staff(s, key, phone, name));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        return result.Value!;
    }

    private async Task<IReadOnlyList<CustomerListItemDto>> CustomersAsync(OrdersScenario s)
        => (await s.Service.ListCustomersAsync(new CustomerListQuery())).Items;

    [Fact]
    public async Task Merge_moves_orders_and_removes_the_duplicate()
    {
        var s = Build();
        await PlaceAsync(s, "m-1", "03001234567");
        await PlaceAsync(s, "m-2", "03219876543", "A. Raza");
        var customers = await CustomersAsync(s);
        Assert.Equal(2, customers.Count);
        var keep = customers.Single(c => c.NormalizedPhone == "+923001234567");
        var dupe = customers.Single(c => c.NormalizedPhone == "+923219876543");

        var merged = await s.Service.MergeCustomersAsync(keep.Id, new MergeCustomersRequest(dupe.Id));
        Assert.True(merged.IsSuccess, merged.Failure?.Code);
        Assert.Equal(2, merged.Value!.OrderCount);

        var after = await CustomersAsync(s);
        var only = Assert.Single(after);
        Assert.Equal(keep.Id, only.Id);
        var orders = await _db.Orders.IgnoreQueryFilters().ToListAsync();
        Assert.All(orders, o => Assert.Equal(keep.Id, o.CustomerId));
    }

    [Fact]
    public async Task Correct_phone_refuses_a_number_another_customer_holds()
    {
        var s = Build();
        await PlaceAsync(s, "p-1", "03001234567");
        await PlaceAsync(s, "p-2", "03219876543");
        var customers = await CustomersAsync(s);
        var first = customers.Single(c => c.NormalizedPhone == "+923001234567");

        var clash = await s.Service.CorrectCustomerPhoneAsync(
            first.Id, new CorrectCustomerPhoneRequest("0321 9876543"));
        Assert.False(clash.IsSuccess);
        Assert.Equal("orders.customer_phone_taken", clash.Failure!.Code);

        var fixedPhone = await s.Service.CorrectCustomerPhoneAsync(
            first.Id, new CorrectCustomerPhoneRequest("0333 5551234"));
        Assert.True(fixedPhone.IsSuccess, fixedPhone.Failure?.Code);
        Assert.Equal("+923335551234", fixedPhone.Value!.NormalizedPhone);
    }

    [Fact]
    public async Task Delete_unlinks_orders_and_removes_the_customer()
    {
        var s = Build();
        var order = await PlaceAsync(s, "d-1", "03001234567");
        var customer = Assert.Single(await CustomersAsync(s));

        var deleted = await s.Service.DeleteCustomerAsync(customer.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Code);
        Assert.Empty(await CustomersAsync(s));
        var row = await _db.Orders.IgnoreQueryFilters().SingleAsync(o => o.Id == order.Id);
        Assert.Null(row.CustomerId);
    }

    [Fact]
    public async Task Erase_needs_confirmation_then_anonymises()
    {
        var s = Build();
        var order = await PlaceAsync(s, "e-1", "03001234567");
        var customer = Assert.Single(await CustomersAsync(s));

        var refused = await s.Service.EraseCustomerAsync(customer.Id, new EraseCustomerRequest(false));
        Assert.False(refused.IsSuccess);

        var erased = await s.Service.EraseCustomerAsync(customer.Id, new EraseCustomerRequest(true));
        Assert.True(erased.IsSuccess, erased.Failure?.Code);
        var detail = await s.Service.GetCustomerAsync(customer.Id);
        Assert.Equal("Erased customer", detail.Value!.DisplayName);
        var row = await _db.Orders.IgnoreQueryFilters().SingleAsync(o => o.Id == order.Id);
        Assert.Equal("Erased customer", row.CustomerName);
    }

    [Fact]
    public async Task Export_carries_the_customer_and_their_orders()
    {
        var s = Build();
        await PlaceAsync(s, "x-1", "03001234567");
        var customer = Assert.Single(await CustomersAsync(s));

        var export = await s.Service.ExportCustomerAsync(customer.Id);
        Assert.True(export.IsSuccess, export.Failure?.Code);
        Assert.Equal(customer.Id, export.Value!.Customer.Id);
        Assert.Single(export.Value.Orders);
    }

    [Fact]
    public async Task Cancelled_orders_do_not_count_toward_the_customer()
    {
        var s = Build();
        await PlaceAsync(s, "h-1", "03001234567", "Real Name");
        var cancelled = await PlaceAsync(s, "h-2", "03001234567", "Fake Name");
        await OrdersSeed.TransitionAsync(s, cancelled, OrderStatus.Cancelled);

        var customer = Assert.Single(await CustomersAsync(s));
        Assert.Equal(1, customer.OrderCount);
        Assert.Equal("Real Name", customer.DisplayName);
    }
}
