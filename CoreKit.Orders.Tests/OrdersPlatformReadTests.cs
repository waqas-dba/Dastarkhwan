using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// D-127 (B-17): the platform-support order reads. The tenant id is explicit
/// (the Subscription platform precedent), the platform.support.read
/// permission is re-checked in-layer through the platform check, and the
/// read never crosses tenants: another tenant's order is absent from the
/// list and answers orders.not_found on detail — the tenant plane's own
/// discipline, carried to the platform plane.
/// </summary>
public sealed class OrdersPlatformReadTests : IDisposable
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

    public OrdersPlatformReadTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build(FakeOrdersPermissionChecker permissions) => OrdersSeed.Build(_db, _tenant, _time, _actor,
        _stores, _lookup, _validator, _availability, _menuReader, permissions, _tenantStatus);

    private static FakeOrdersPermissionChecker SupportReader() => new(allowAll: false,
        OrdersPermissionNames.View, OrdersPermissionNames.Create, OrdersPermissionNames.Update,
        OrdersPermissionNames.PaymentsConfirm, OrdersPermissionNames.PlatformSupportRead);

    [Fact]
    public async Task Platform_reads_list_and_detail_for_the_named_tenant()
    {
        var s = Build(SupportReader());
        var order = await OrdersSeed.CreateConfirmedAsync(s, "plat-1");

        var list = await s.Service.ListOrdersForTenantAsync(s.TenantId, new OrderListQuery());
        var listed = Assert.Single(list.Items);
        Assert.Equal(order.Id, listed.Id);
        Assert.Equal(1, list.TotalCount);

        var detail = await s.Service.GetOrderForTenantAsync(s.TenantId, order.Id);
        Assert.True(detail.IsSuccess, detail.Failure?.Code);
        Assert.Equal(order.OrderNumber, detail.Value!.OrderNumber);
        Assert.NotEmpty(detail.Value.Items);
    }

    [Fact]
    public async Task Platform_reads_never_cross_tenants()
    {
        var s = Build(SupportReader());
        var order = await OrdersSeed.CreateConfirmedAsync(s, "plat-2");
        var otherTenant = Guid.NewGuid();

        var list = await s.Service.ListOrdersForTenantAsync(otherTenant, new OrderListQuery());
        Assert.Empty(list.Items);
        Assert.Equal(0, list.TotalCount);

        var detail = await s.Service.GetOrderForTenantAsync(otherTenant, order.Id);
        Assert.False(detail.IsSuccess);
        Assert.Equal("orders.not_found", detail.Failure!.Code);
        Assert.Equal(404, detail.Failure.HttpStatus);
    }

    [Fact]
    public async Task Platform_reads_fail_closed_without_the_support_permission()
    {
        var tenantOnly = new FakeOrdersPermissionChecker(allowAll: false,
            OrdersPermissionNames.View, OrdersPermissionNames.Create, OrdersPermissionNames.Update,
            OrdersPermissionNames.PaymentsConfirm);
        var s = Build(tenantOnly);
        var order = await OrdersSeed.CreateConfirmedAsync(s, "plat-3");

        var list = await s.Service.ListOrdersForTenantAsync(s.TenantId, new OrderListQuery());
        Assert.Empty(list.Items);
        Assert.Equal(0, list.TotalCount);

        var detail = await s.Service.GetOrderForTenantAsync(s.TenantId, order.Id);
        Assert.False(detail.IsSuccess);
        Assert.Equal("orders.forbidden", detail.Failure!.Code);
        Assert.Equal(403, detail.Failure.HttpStatus);
    }

    [Fact]
    public async Task Platform_list_honours_the_tenant_list_filters()
    {
        var s = Build(SupportReader());
        var confirmed = await OrdersSeed.CreateConfirmedAsync(s, "plat-4a");
        await OrdersSeed.CreatePendingAsync(s, "plat-4b");

        var filtered = await s.Service.ListOrdersForTenantAsync(s.TenantId,
            new OrderListQuery(Status: OrderStatus.Confirmed));
        var listed = Assert.Single(filtered.Items);
        Assert.Equal(confirmed.Id, listed.Id);
    }
}
