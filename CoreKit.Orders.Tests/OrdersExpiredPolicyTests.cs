using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// D-127 (B-16), the Orders leg of the expired-subscription policy: when
/// the subscription lapses, entitlement-driven channel eligibility drops
/// (modelled here by the availability fake answering ineligible — in the
/// composed host that verdict IS the entitlement gate's answer), so NEW
/// placements fail with orders.channel_not_eligible; but settling EXISTING
/// business stays on — recording a payment, and refunding one, on an
/// order placed before the lapse both succeed unchanged.
/// </summary>
public sealed class OrdersExpiredPolicyTests : IDisposable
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

    public OrdersExpiredPolicyTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor,
        _stores, _lookup, _validator, _availability, _menuReader,
        new FakeOrdersPermissionChecker(allowAll: true), _tenantStatus);

    [Fact]
    public async Task After_lapse_new_placements_fail_but_existing_orders_still_settle_and_refund()
    {
        var s = Build();
        var paidOrder = await OrdersSeed.CreateConfirmedAsync(s, "lapse-paid");
        var paid = await s.Service.RecordPaymentAsync(paidOrder.Id,
            new RecordOrderPaymentRequest(paidOrder.Total, OrderPaymentMethod.Cash, "lapse-paid-collection"));
        Assert.True(paid.IsSuccess, paid.Failure?.Code);
        var openOrder = await OrdersSeed.CreateConfirmedAsync(s, "lapse-open");

        // The lapse: eligibility (the entitlement gate's composed verdict)
        // drops for every channel.
        _availability.Eligible = false;

        var placement = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "lapse-new"));
        Assert.False(placement.IsSuccess);
        Assert.Equal("orders.channel_not_eligible", placement.Failure!.Code);

        // Settling existing business stays on: collect on the order placed
        // before the lapse…
        var collected = await s.Service.RecordPaymentAsync(openOrder.Id,
            new RecordOrderPaymentRequest(openOrder.Total, OrderPaymentMethod.Cash, "lapse-open-collection"));
        Assert.True(collected.IsSuccess, collected.Failure?.Code);
        Assert.Equal(PaymentStatus.Paid, collected.Value!.PaymentStatus);

        // …and refund money collected before the lapse.
        var refunded = await s.Service.RefundPaymentAsync(paidOrder.Id,
            new RefundOrderPaymentRequest(paidOrder.Total, OrderPaymentMethod.Cash, "lapse-refund"));
        Assert.True(refunded.IsSuccess, refunded.Failure?.Code);
        Assert.Equal(PaymentStatus.Refunded, refunded.Value!.PaymentStatus);
        Assert.Equal(paidOrder.Total, refunded.Value.AmountRefunded);
    }

    [Fact]
    public async Task After_lapse_existing_orders_stay_readable()
    {
        var s = Build();
        var order = await OrdersSeed.CreateConfirmedAsync(s, "lapse-read");

        _availability.Eligible = false;

        var read = await s.Service.GetOrderAsync(order.Id);
        Assert.True(read.IsSuccess, read.Failure?.Code);
        var list = await s.Service.ListOrdersAsync(new OrderListQuery());
        Assert.Single(list.Items);
    }
}
