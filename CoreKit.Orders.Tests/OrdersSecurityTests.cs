using System.Reflection;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Tenant isolation and projection discipline (design §12, ORD-11/ORD-13):
/// another tenant's orders are indistinguishable from missing ones on every
/// read; the kitchen queue carries only the orders the kitchen works on
/// (Confirmed/Preparing) and its contract carries no payment surface at all.
/// </summary>
public sealed class OrdersSecurityTests : IDisposable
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

    public OrdersSecurityTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus);

    /// <summary>Registers a second tenant (store + branch) in every fake and
    /// points the tenant context at it: the cross-tenant attacker's seat.</summary>
    private OrdersScenario BuildOtherTenant()
    {
        var otherTenant = Guid.NewGuid();
        var store = _stores.AddStore(otherTenant, slug: "other-store");
        _lookup.AddStore(otherTenant, store.StoreId, "other-store", "Other Store");
        var branch = _stores.AddBranch(otherTenant, store.StoreId, "main", "Other Main");
        _lookup.AddBranch("other-store", branch.BranchId, "main", "Other Main");
        _tenant.Id = otherTenant;
        var service = OrdersSeed.Service(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, _permissions, _tenantStatus);
        return new OrdersScenario(otherTenant, store.StoreId, branch.BranchId, "main",
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), service,
            new FakeDeliveryService(new FakeBranchOrderingSettingsReader(),
                new FakeOrdersStaffMembershipChecker(), _time, _actor));
    }

    [Fact]
    public async Task Another_tenants_order_is_not_found_and_never_listed()
    {
        var s = Build();
        var mine = await OrdersSeed.CreateConfirmedAsync(s, "sec-1");

        var other = BuildOtherTenant();

        var get = await other.Service.GetOrderAsync(mine.Id);
        Assert.False(get.IsSuccess);
        Assert.Equal("orders.not_found", get.Failure!.Code);

        var page = await other.Service.ListOrdersAsync(new OrderListQuery());
        Assert.Equal(0, page.TotalCount);
        Assert.Empty(page.Items);

        // Writes fail closed the same way: no transition, no payment on a
        // foreign order.
        var transition = await other.Service.TransitionAsync(mine.Id,
            new OrderTransitionRequest(TargetStatus: OrderStatus.Preparing, ExpectedConcurrencyStamp: mine.ConcurrencyStamp));
        Assert.False(transition.IsSuccess);
        var payment = await other.Service.RecordPaymentAsync(mine.Id,
            new RecordOrderPaymentRequest(Amount: mine.Total, Method: OrderPaymentMethod.Cash, IdempotencyKey: "sec-1-foreign---"));
        Assert.False(payment.IsSuccess);

        // The owner still sees the untouched order.
        _tenant.Id = s.TenantId;
        var after = await s.Service.GetOrderAsync(mine.Id);
        Assert.Equal(OrderStatus.Confirmed, after.Value!.Status);
        Assert.Equal(PaymentStatus.Unpaid, after.Value.PaymentStatus);
    }

    [Fact]
    public async Task The_kitchen_queue_contains_only_confirmed_and_preparing_orders()
    {
        var s = Build();
        var pending = await OrdersSeed.CreatePendingAsync(s, "sec-kitchen-1");
        var confirmed = await OrdersSeed.CreateConfirmedAsync(s, "sec-kitchen-2");
        var preparing = await OrdersSeed.CreatePreparingAsync(s, "sec-kitchen-3");
        var ready = await OrdersSeed.CreateReadyAsync(s, "sec-kitchen-4");
        var cancelled = await OrdersSeed.TransitionAsync(s,
            await OrdersSeed.CreatePendingAsync(s, "sec-kitchen-5"), OrderStatus.Cancelled);

        var queue = await s.Service.GetKitchenQueueAsync(s.BranchId);

        Assert.True(queue.IsSuccess, queue.Failure?.Code);
        var ids = queue.Value!.Orders.Select(o => o.Id).ToHashSet();
        Assert.Equal(new[] { confirmed.Id, preparing.Id }.ToHashSet(), ids);
        Assert.DoesNotContain(pending.Id, ids);
        Assert.DoesNotContain(ready.Id, ids);
        Assert.DoesNotContain(cancelled.Id, ids);
        Assert.All(queue.Value!.Orders, o => Assert.NotEmpty(o.Items));
    }

    [Fact]
    public void The_kitchen_queue_contract_carries_no_payment_fields()
    {
        // The projection discipline is contractual (§12): the kitchen DTO has
        // no payment status, no amounts, no totals — there is nothing for a
        // kitchen caller to leak even by accident.
        var offenders = typeof(KitchenOrderDto).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .Where(n => n.Contains("Payment", StringComparison.Ordinal)
                     || n.Contains("Amount", StringComparison.Ordinal)
                     || n.Contains("Total", StringComparison.Ordinal)
                     || n.Contains("Price", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(offenders);
    }
}
