using CoreKit.Delivery.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using CoreKit.Orders.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Today tools backend (2027-01-02): today live summary aggregates
/// and branch scope, delivery-paused placement refusal (pickup
/// unaffected), and move-bill to a free/occupied table.
/// </summary>
public sealed class OrdersTodayToolsTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    // 2027-01-02 10:00 UTC = 15:00 Karachi.
    private readonly TestTime _time = new()
    {
        Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero)
    };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchTableResolver _tableNames = new();

    public OrdersTodayToolsTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor,
        _stores, _lookup, _validator, _availability, _menuReader, _permissions,
        _tenantStatus, tableNames: _tableNames);

    private static CreateStaffOrderRequest DeliveryRequest(OrdersScenario s, string key)
        => new(
            BranchId: s.BranchId,
            Channel: OrderChannel.Staff,
            OrderType: OrderType.Delivery,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Delivery Customer",
            CustomerPhone: "03001234567",
            IdempotencyKey: OrdersSeed.PadKey(key),
            DeliveryAddress: "House 1, Street 2, Rawalpindi");

    [Fact]
    public async Task Today_summary_aggregates_waiting_active_cod_delivery_tables_and_cash()
    {
        var s = Build();
        // Waiting: one pending takeaway (2 x 500).
        _time.Now = new DateTimeOffset(2027, 1, 2, 9, 30, 0, TimeSpan.Zero);
        await OrdersSeed.CreatePendingAsync(s, "today-waiting");
        // Active + COD + delivery to-send: confirmed delivery, unpaid.
        _time.Now = new DateTimeOffset(2027, 1, 2, 9, 45, 0, TimeSpan.Zero);
        var delivery = (await s.Service.CreateStaffOrderAsync(
            DeliveryRequest(s, "today-delivery"))).Value!;
        await OrdersSeed.TransitionAsync(s, delivery, OrderStatus.Confirmed);
        // Cash collected: completed order paid in cash today.
        _time.Now = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero);
        var completed = await OrdersSeed.CreateCompletedAsync(s, "today-done");
        var paid = await s.Service.RecordPaymentAsync(completed.Id,
            new RecordOrderPaymentRequest(completed.Total, OrderPaymentMethod.Cash, "today-pay"));
        Assert.True(paid.IsSuccess, paid.Failure?.Code);
        // Historical bank row (new recordings are cash-only).
        _db.OrderPayments.Add(new OrderPayment
        {
            Id = Guid.NewGuid(), OrderId = completed.Id,
            Method = OrderPaymentMethod.BankTransferManual, Amount = 200m,
            Status = PaymentStatus.Paid, IdempotencyKey = "today-bank",
            CreatedAtUtc = _time.Now.UtcDateTime
        });
        await _db.SaveChangesAsync();
        // Tables: one eating, one bill asked.
        var table1 = Guid.NewGuid();
        var table2 = Guid.NewGuid();
        _tableNames.AddTable(s.TenantId, s.BranchId, table1, "T1");
        _tableNames.AddTable(s.TenantId, s.BranchId, table2, "T2");
        var eating = (await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, table1))).Value!;
        var bill = (await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, table2))).Value!;
        await s.Service.RequestSessionBillAsync(bill.Id);
        Assert.NotNull(eating);

        var result = await s.Service.GetTodayLiveSummaryAsync();
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var r = result.Value!;
        Assert.Equal(1000m, r.WaitingValue);
        Assert.Equal(30d, r.AverageWaitMinutes);
        Assert.Equal(delivery.Total, r.ActiveValue);
        Assert.Equal(1, r.CodOrderCount);
        Assert.Equal(delivery.Id, r.OldestUnpaidOrderId);
        Assert.Equal(15, r.OldestUnpaidMinutes);
        Assert.Equal(1, r.DeliveryToSend);
        Assert.Equal(0, r.DeliveryOnWay);
        Assert.Equal(15, r.DeliveryOldestMinutes);
        Assert.Equal(1, r.TablesEating);
        Assert.Equal(1, r.TablesBillAsked);
        Assert.Equal(completed.Total, r.CashCollected);
        Assert.Equal(200m, r.BankCollected);
        Assert.Null(r.BranchId);

        var scoped = await s.Service.GetTodayLiveSummaryAsync(s.BranchId);
        Assert.True(scoped.IsSuccess, scoped.Failure?.Code);
        Assert.Equal(s.BranchId, scoped.Value!.BranchId);
        Assert.Equal(r.WaitingValue, scoped.Value.WaitingValue);
    }

    [Fact]
    public async Task Today_summary_refuses_an_unassigned_branch_and_the_money_gate()
    {
        var s = Build();
        var otherBranch = Guid.NewGuid();
        _stores.AddBranchWithId(s.TenantId, s.StoreId, otherBranch, "thori", "Thori", isMain: false);

        // Branch-scoped caller assigned only to the main branch.
        var guard = new FakeBranchAccessGuard()
            .GrantBranch(OrdersPermissionNames.View, s.BranchId)
            .GrantBranch(OrdersPermissionNames.MembersRead, s.BranchId);
        var scopedService = OrdersSeed.Service(_db, _tenant, _time, _actor,
            _stores, _lookup, _validator, _availability, _menuReader,
            new FakeOrdersPermissionChecker(false,
                OrdersPermissionNames.View, OrdersPermissionNames.MembersRead),
            _tenantStatus, branchGuard: guard);

        var refused = await scopedService.GetTodayLiveSummaryAsync(otherBranch);
        Assert.False(refused.IsSuccess);
        Assert.Equal(403, refused.Failure!.HttpStatus);
        var allowed = await scopedService.GetTodayLiveSummaryAsync(s.BranchId);
        Assert.True(allowed.IsSuccess, allowed.Failure?.Code);

        // Waiter shape: orders.view alone never sees the money summary.
        var waiterService = OrdersSeed.Service(_db, _tenant, _time, _actor,
            _stores, _lookup, _validator, _availability, _menuReader,
            new FakeOrdersPermissionChecker(false, OrdersPermissionNames.View),
            _tenantStatus);
        var denied = await waiterService.GetTodayLiveSummaryAsync();
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.Failure!.HttpStatus);
    }

    [Fact]
    public async Task Delivery_paused_refuses_delivery_only_and_existing_orders_continue()
    {
        var s = Build();
        var existing = (await s.Service.CreateStaffOrderAsync(
            DeliveryRequest(s, "pause-existing"))).Value!;
        await OrdersSeed.TransitionAsync(s, existing, OrderStatus.Confirmed);

        _availability.DeliveryPaused = true;
        var refused = await s.Service.CreateStaffOrderAsync(
            DeliveryRequest(s, "pause-new"));
        Assert.False(refused.IsSuccess);
        Assert.Equal("orders.delivery_paused", refused.Failure!.Code);
        Assert.Contains("Pickup is available", refused.Failure.Message);

        // Pickup still trades.
        var pickup = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "pause-pickup"));
        Assert.True(pickup.IsSuccess, pickup.Failure?.Code);

        // The existing delivery order still moves through its life.
        var preparing = await s.Service.TransitionAsync(existing.Id,
            new OrderTransitionRequest(OrderStatus.Preparing,
                ExpectedConcurrencyStamp: (await s.Service.GetOrderAsync(existing.Id)).Value!.ConcurrencyStamp));
        Assert.True(preparing.IsSuccess, preparing.Failure?.Code);
        Assert.Contains(s.Delivery.Jobs.Values,
            j => j.OrderId == existing.Id && j.Status == DeliveryStatus.AwaitingDispatch);
    }

    [Fact]
    public async Task Move_bill_to_free_table_moves_session_and_occupied_is_refused()
    {
        _tableNames.Strict = true;
        var s = Build();
        var table1 = Guid.NewGuid();
        var table2 = Guid.NewGuid();
        var table3 = Guid.NewGuid();
        _tableNames.AddTable(s.TenantId, s.BranchId, table1, "T1");
        _tableNames.AddTable(s.TenantId, s.BranchId, table2, "T2");
        _tableNames.AddTable(s.TenantId, s.BranchId, table3, "T3");
        var session = (await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, table1))).Value!;
        var other = (await s.Service.OpenTableSessionAsync(
            new OpenTableSessionRequest(s.BranchId, table3))).Value!;

        var occupied = await s.Service.MoveTableSessionAsync(session.Id,
            new MoveTableSessionRequest(table3));
        Assert.False(occupied.IsSuccess);
        Assert.Equal("orders.table_occupied", occupied.Failure!.Code);
        Assert.Equal(409, occupied.Failure.HttpStatus);

        var moved = await s.Service.MoveTableSessionAsync(session.Id,
            new MoveTableSessionRequest(table2));
        Assert.True(moved.IsSuccess, moved.Failure?.Code);
        Assert.Equal(table2, moved.Value!.TableId);
        Assert.Equal("T2", moved.Value.TableName);
        Assert.Equal(table1, moved.Value.LastMovedFromTableId);
        Assert.Equal("T1", moved.Value.LastMovedFromTableName);
        Assert.NotNull(moved.Value.LastMovedAtUtc);
        Assert.Equal(_actor, moved.Value.LastMovedByUserId);
        Assert.Equal(other.TableId, table3);

        // Same table again: idempotent success.
        var again = await s.Service.MoveTableSessionAsync(session.Id,
            new MoveTableSessionRequest(table2));
        Assert.True(again.IsSuccess, again.Failure?.Code);

        // Foreign/inactive target: plain not-found.
        var foreign = await s.Service.MoveTableSessionAsync(session.Id,
            new MoveTableSessionRequest(Guid.NewGuid()));
        Assert.False(foreign.IsSuccess);
        Assert.Equal(404, foreign.Failure!.HttpStatus);
    }
}
