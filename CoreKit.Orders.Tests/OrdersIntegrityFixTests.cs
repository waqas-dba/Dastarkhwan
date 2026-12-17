using CoreKit.Catalog.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// 2026-12-13 full-audit integrity fixes, Orders side:
/// ARCH-01 — the post-commit cancel fan-out legs are independently
/// non-fatal (a Delivery failure neither 500s a committed cancel nor
/// skips the COD leg, and vice versa);
/// L4 F-1 — a committed refund notifies the COD lifecycle to reopen,
/// non-fatally;
/// L3 F-1 / L4 F-5 — placement brackets validation with published-menu
/// reads so names/deltas snapshot from the version that was priced,
/// and a charged modifier missing from the snapshot payload is a hard
/// failure, never a silent drop.
/// </summary>
public sealed class OrdersIntegrityFixTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeOrderCodLifecyclePort _cod = new();

    public OrdersIntegrityFixTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(_db, _tenant, _time, _actor, _stores, _lookup,
        _validator, _availability, _menuReader, _permissions, _tenantStatus, cod: _cod);

    // ---- ARCH-01 ----

    [Fact]
    public async Task Cancel_delivery_leg_throws_cancel_still_succeeds_and_cod_leg_runs()
    {
        var s = Build();
        var pending = await OrdersSeed.CreatePendingAsync(s, "arch01-delivery-throws");
        s.Delivery.ThrowOnCancel = true;

        var result = await s.Service.TransitionAsync(pending.Id,
            new OrderTransitionRequest(TargetStatus: OrderStatus.Cancelled,
                ExpectedConcurrencyStamp: pending.ConcurrencyStamp));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(OrderStatus.Cancelled, result.Value!.Status);
        Assert.Contains(pending.Id, s.Delivery.CancelCalls);
        Assert.Contains(pending.Id, _cod.CancelCalls);
    }

    [Fact]
    public async Task Cancel_cod_leg_throws_cancel_still_succeeds_and_delivery_leg_ran()
    {
        var s = Build();
        var pending = await OrdersSeed.CreatePendingAsync(s, "arch01-cod-throws");
        _cod.ThrowOnCancel = true;

        var result = await s.Service.TransitionAsync(pending.Id,
            new OrderTransitionRequest(TargetStatus: OrderStatus.Cancelled,
                ExpectedConcurrencyStamp: pending.ConcurrencyStamp));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(OrderStatus.Cancelled, result.Value!.Status);
        Assert.Contains(pending.Id, s.Delivery.CancelCalls);
        Assert.Contains(pending.Id, _cod.CancelCalls);
    }

    // ---- L4 F-1 (Orders side: refund notifies COD, non-fatally) ----

    private async Task<OrderDetailDto> CreateCollectedDeliveryOrderAsync(OrdersScenario s, string key)
    {
        var created = await s.Service.CreateStaffOrderAsync(new CreateStaffOrderRequest(
            BranchId: s.BranchId, Channel: OrderChannel.Staff, OrderType: OrderType.Delivery,
            Lines: new[] { new OrderLineRequest(s.BurgerItemId, s.LargeVariantId, new[] { s.CheeseId }, 1) },
            CustomerName: "Delivery Customer", CustomerPhone: "03001234567",
            IdempotencyKey: OrdersSeed.PadKey(key), DeliveryAddress: "House 1, Street 2, Rawalpindi"));
        Assert.True(created.IsSuccess, created.Failure?.Code);
        return await OrdersSeed.CollectCodAsync(s, created.Value!);
    }

    [Fact]
    public async Task Refund_of_collected_delivery_order_notifies_cod_reopen()
    {
        var s = Build();
        var collected = await CreateCollectedDeliveryOrderAsync(s, "l4f1-refund-hook");

        var refunded = await s.Service.RefundPaymentAsync(collected.Id,
            new RefundOrderPaymentRequest(Amount: collected.Total,
                Method: OrderPaymentMethod.Cash, IdempotencyKey: "l4f1-refund-hook-refund"));

        Assert.True(refunded.IsSuccess, refunded.Failure?.Code);
        Assert.Contains(collected.Id, _cod.RefundCalls);
    }

    [Fact]
    public async Task Refund_cod_hook_throws_refund_still_succeeds()
    {
        var s = Build();
        var collected = await CreateCollectedDeliveryOrderAsync(s, "l4f1-refund-hook-throws");
        _cod.ThrowOnRefund = true;

        var refunded = await s.Service.RefundPaymentAsync(collected.Id,
            new RefundOrderPaymentRequest(Amount: collected.Total,
                Method: OrderPaymentMethod.Cash, IdempotencyKey: "l4f1-refund-hook-throws-refund"));

        Assert.True(refunded.IsSuccess, refunded.Failure?.Code);
        Assert.Equal(PaymentStatus.Refunded, refunded.Value!.PaymentStatus);
        Assert.Contains(collected.Id, _cod.RefundCalls);
    }

    // ---- L3 F-1 / L4 F-5 (snapshot consistency) ----

    [Fact]
    public async Task Republish_between_validation_and_snapshot_never_mixes_versions()
    {
        var s = Build();
        // The menu "republishes" mid-placement: during validation the
        // burger is renamed and the cheese delta moves 80 -> 100. Phase 2
        // single-read (Lane D, L3 F-1 / L4 F-5 root fix): the validator
        // returns the snapshot payload from the SAME published-snapshot
        // read that priced the line, so placement snapshots that one
        // version whole — never the old name with the new delta or vice
        // versa — with no second menu read and no re-validation bracket.
        _validator.OnValidate = () =>
        {
            var item = _menuReader.Items[s.BurgerItemId];
            _menuReader.Items[s.BurgerItemId] = item with
            {
                Name = "Chicken Burger Deluxe",
                Modifiers = item.Modifiers
                    .Select(m => m.ModifierId == s.CheeseId ? m with { PriceDelta = 100m } : m)
                    .ToArray()
            };
        };

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "l3f1-republish"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        var line = Assert.Single(result.Value!.Items);
        Assert.Equal("Chicken Burger Deluxe", line.ProductName);
        var cheese = Assert.Single(line.Modifiers, m => m.ModifierId == s.CheeseId);
        Assert.Equal(100m, cheese.PriceDelta);
        // Exactly one validation: pricing and naming came from the same
        // snapshot read, so there is nothing to re-validate.
        Assert.Equal(1, _validator.Requests.Count);
    }

    [Fact]
    public async Task Charged_modifier_missing_from_snapshot_payload_fails_placement()
    {
        var s = Build();
        // The validator charges for cheese, but the snapshot payload no
        // longer carries it (republish removed it). Placement must fail
        // hard — the modifier must never be silently dropped from the
        // kitchen/receipt snapshot.
        _validator.OnValidate = () =>
        {
            var item = _menuReader.Items[s.BurgerItemId];
            _menuReader.Items[s.BurgerItemId] = item with
            {
                Modifiers = item.Modifiers.Where(m => m.ModifierId != s.CheeseId).ToArray()
            };
        };

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "l4f5-missing-modifier"));

        Assert.False(result.IsSuccess);
        Assert.Equal("catalog.modifier_invalid", result.Failure!.Code);
    }

    [Fact]
    public async Task Unchanged_menu_validates_once_and_snapshots_as_before()
    {
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "l3f1-unchanged"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Single(_validator.Requests);
        var line = Assert.Single(result.Value!.Items);
        Assert.Equal("Chicken Burger", line.ProductName);
        Assert.Equal("Large", line.VariantName);
        Assert.Equal(80m, Assert.Single(line.Modifiers, m => m.ModifierId == s.CheeseId).PriceDelta);
    }
}
