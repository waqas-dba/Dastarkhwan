using System.Reflection;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Services;
using CoreKit.Orders.Persistence.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Delivery-extraction review fixes on the Orders side: M1 (post-commit
/// delivery-job creation failure is non-fatal to placement, including the
/// idempotent replay) and C1/H1 (the RemoveOrderRiderColumns migration
/// enters RLS system scope before its data statements and normalizes
/// every legacy delivery FulfillmentStatus value the pickup-only enum
/// can no longer parse).
/// </summary>
public sealed class OrdersDeliveryExtractionFixTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();

    public OrdersDeliveryExtractionFixTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Delivery_job_failure_is_non_fatal_to_placement_and_replay()
    {
        var s = OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
            _validator, _availability, _menuReader, _permissions, _tenantStatus);
        s.Delivery.ThrowOnEnsureJob = true;
        var request = OrdersSeed.StaffRequest(s, "m1-1", orderType: OrderType.Delivery) with
        { DeliveryAddress = "House 1, Street 2" };

        var placed = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(placed.IsSuccess, placed.Failure?.Code);

        // The idempotent replay (the heal path) is equally non-fatal.
        var replay = await s.Service.CreateStaffOrderAsync(request);
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(placed.Value!.Id, replay.Value!.Id);
    }

    [Fact]
    public async Task Board_facts_keep_active_orders_beyond_the_completed_cap()
    {
        var tenantId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        Order Row(int i, OrderStatus status, DateTime created) => new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = Guid.NewGuid(),
            BranchId = branchId, OrderNumber = $"DK-{i:D4}",
            Channel = OrderChannel.Website, OrderType = OrderType.Delivery,
            OrderStatus = status, CustomerName = "C", CustomerPhone = "03001234567",
            Currency = "PKR", IdempotencyKey = $"k-{i}",
            IdempotencyFingerprint = new string('a', 64), CreatedAtUtc = created
        };
        // Three OLDEST orders are still active; 205 newer Completed
        // orders would fill a shared newest-200 cap and push them off.
        var active = Enumerable.Range(0, 3)
            .Select(i => Row(i, OrderStatus.Ready, start.AddMinutes(i))).ToArray();
        _db.Orders.AddRange(active);
        _db.Orders.AddRange(Enumerable.Range(10, 205).Select(i =>
            Row(i, OrderStatus.Completed, start.AddDays(1).AddMinutes(i))));
        _db.Orders.Add(Row(900, OrderStatus.Cancelled, start.AddDays(2)));
        _db.Orders.Add(Row(901, OrderStatus.Rejected, start.AddDays(2)));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var board = await new OrderDeliveryFactsReader(_db)
            .ListDeliveryOrderFactsAsync(tenantId, branchId);
        var facts = board.Items;

        Assert.Equal(203, facts.Count);
        Assert.Equal(3, board.TotalActive);
        Assert.False(board.Truncated);
        Assert.All(active, a => Assert.Contains(facts, f => f.OrderId == a.Id));
        Assert.Equal(200, facts.Count(f => f.OrderStatus == OrderStatus.Completed));
        Assert.DoesNotContain(facts, f => f.OrderStatus is OrderStatus.Cancelled or OrderStatus.Rejected);
    }

    [Fact]
    public void Remove_order_rider_columns_migration_normalizes_legacy_values_under_system_scope()
    {
        var builder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        var up = typeof(RemoveOrderRiderColumns).GetMethod("Up",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        up.Invoke(new RemoveOrderRiderColumns(), new object[] { builder });
        var sql = builder.Operations.OfType<SqlOperation>().Select(o => o.Sql).ToArray();

        // H1: system scope is entered before any data statement.
        Assert.Equal("SET LOCAL app.is_system = 'true';", sql[0]);
        // C1: order rows normalized to the pickup placeholder...
        Assert.Contains(sql, s => s.Contains(
            "UPDATE orders.\"ORD_Orders\" SET \"FulfillmentStatus\" = 'AwaitingPickup'")
            && s.Contains("'AwaitingDispatch','Dispatched','Delivered','DeliveryFailed'"));
        // ...migrated delivery history deleted (both legs)...
        Assert.Contains(sql, s => s.StartsWith("DELETE FROM orders.\"ORD_OrderStatusHistory\"")
            && s.Contains("\"FromFulfillmentStatus\" IN"));
        // ...and no surviving history row keeps a legacy name in either
        // fulfilment column (enum parse can never throw on the timeline).
        Assert.Contains(sql, s => s.Contains("SET \"FromFulfillmentStatus\" = NULL"));
        Assert.Contains(sql, s => s.Contains("SET \"ToFulfillmentStatus\" = NULL"));
    }
}
