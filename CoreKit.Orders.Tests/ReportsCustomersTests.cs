using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Reports &amp; customers prototype (2026-12-31) reads: customer-book
/// filter/sort/counts and paged best-selling food, server-side over
/// genuine orders. Same placement-driven harness as OrdersCustomerTests.
/// </summary>
public sealed class ReportsCustomersTests : IDisposable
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

    public ReportsCustomersTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, _settings, _membership, _tableContexts);

    private static CreateStaffOrderRequest Staff(OrdersScenario s, string key, string phone, string name)
        => OrdersSeed.StaffRequest(s, key, orderType: OrderType.Takeaway) with
        {
            CustomerName = name,
            CustomerPhone = phone,
        };

    private static async Task CompleteAsync(OrdersScenario s, OrderDetailDto order)
    {
        var confirmed = await OrdersSeed.TransitionAsync(s, order, OrderStatus.Confirmed);
        var preparing = await OrdersSeed.TransitionAsync(s, confirmed, OrderStatus.Preparing);
        var ready = await OrdersSeed.TransitionAsync(s, preparing, OrderStatus.Ready);
        var handed = await s.Service.AdvanceFulfillmentAsync(ready.Id,
            new AdvanceFulfillmentRequest(TargetStatus: FulfillmentStatus.HandedOver,
                ExpectedConcurrencyStamp: ready.ConcurrencyStamp));
        Assert.True(handed.IsSuccess, handed.Failure?.Code);
        await OrdersSeed.TransitionAsync(s, handed.Value!, OrderStatus.Completed);
    }

    [Fact]
    public async Task Book_filters_counts_and_spend_are_server_side_over_genuine_orders()
    {
        var s = Build();
        var rc = (IReportsCustomersService)s.Service;
        // Ahmad: two orders (repeat), first completed. Fatima: one (new).
        var first = await s.Service.CreateStaffOrderAsync(
            Staff(s, "rc-1", "03001234567", "Ahmad Raza"));
        Assert.True(first.IsSuccess, first.Failure?.Code);
        await CompleteAsync(s, first.Value!);
        _time.Now = _time.Now.AddHours(1);
        Assert.True((await s.Service.CreateStaffOrderAsync(
            Staff(s, "rc-2", "03001234567", "Ahmad Raza"))).IsSuccess);
        Assert.True((await s.Service.CreateStaffOrderAsync(
            Staff(s, "rc-3", "03007654321", "Fatima Khan"))).IsSuccess);

        var summary = await rc.GetCustomerBookSummaryAsync(null);
        Assert.Equal(2, summary.Total);
        Assert.Equal(1, summary.Repeat);
        Assert.Equal(1, summary.New);
        Assert.Equal(0, summary.Away);

        var repeat = await rc.ListCustomerBookAsync(null, "repeat", "most", 1, 10, null);
        var ahmad = Assert.Single(repeat.Items);
        Assert.Equal("Ahmad Raza", ahmad.DisplayName);
        Assert.Equal(2, ahmad.OrderCount);
        Assert.Equal(1, repeat.TotalCount);

        var byName = await rc.ListCustomerBookAsync(null, "all", "name", 1, 1, null);
        Assert.Equal(2, byName.TotalCount);
        Assert.Equal("Ahmad Raza", Assert.Single(byName.Items).DisplayName);

        var spend = await rc.GetCustomerSpendAsync(ahmad.Id);
        Assert.True(spend.IsSuccess, spend.Failure?.Code);
        // Finished-order spend = the completed order's total.
        Assert.Equal(first.Value!.Total, spend.Value!.TotalSpent);
    }

    [Fact]
    public async Task Top_products_page_searches_and_pages_server_side()
    {
        var s = Build();
        var rc = (IReportsCustomersService)s.Service;
        var from = _time.Now.UtcDateTime.AddDays(-1);
        var to = _time.Now.UtcDateTime.AddDays(1);
        var none = await rc.GetTopProductsPageAsync(
            from, to, null, "no-such-food", "sold", 1, 5);
        Assert.True(none.IsSuccess, none.Failure?.Code);
        Assert.Equal(0, none.Value!.TotalCount);
        Assert.Empty(none.Value.Items);

        var placed = await s.Service.CreateStaffOrderAsync(
            Staff(s, "rc-food", "03001234567", "Ahmad Raza"));
        Assert.True(placed.IsSuccess, placed.Failure?.Code);
        await CompleteAsync(s, placed.Value!);
        var page = await rc.GetTopProductsPageAsync(from, to, null, null, "money", 1, 1);
        Assert.True(page.IsSuccess, page.Failure?.Code);
        Assert.True(page.Value!.TotalCount >= 1);
        Assert.Single(page.Value.Items);
    }
}
