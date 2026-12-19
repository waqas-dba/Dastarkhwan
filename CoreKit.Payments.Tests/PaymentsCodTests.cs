using System.Security.Claims;
using CoreKit.Payments.Contracts;
using CoreKit.Payments.Persistence;
using CoreKit.Payments.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Payments.Tests;

internal sealed class TestTenant : ICurrentTenant
{
    public Guid? Id { get; set; }
    public bool IsResolved => Id.HasValue;
    public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
    public IDisposable Change(Guid? tenantId) { var p = Id; Id = tenantId; return new R(this, p); }
    private sealed class R(TestTenant t, Guid? p) : IDisposable { public void Dispose() => t.Id = p; }
}
internal sealed class FakePerms : IPaymentsPermissionChecker
{
    public bool AllowAll = true; public HashSet<string> Allowed = new();
    public bool DenyFresh;
    public Task<bool> HasPermissionAsync(string p, CancellationToken ct = default) => Task.FromResult(AllowAll || Allowed.Contains(p));
    public Task<bool> HasFreshPermissionAsync(string p, CancellationToken ct = default)
        => Task.FromResult(!DenyFresh && (AllowAll || Allowed.Contains(p)));
}
internal sealed class FakeStatus : IPaymentsTenantStatusChecker
{ public bool Active = true; public Task<bool> IsActiveAsync(Guid t, CancellationToken ct = default) => Task.FromResult(Active); }
internal sealed class FakeOrders : IPaymentsOrderPort
{
    public Dictionary<Guid, PaymentsOrderFactsDto> Orders = new();
    public List<(Guid OrderId, decimal Amount, string Key)> Ledger = new();
    public Task<PaymentsOrderFactsDto?> GetOrderAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
        => Task.FromResult(Orders.TryGetValue(orderId, out var o) && o.TenantId == tenantId ? o : null);
    public Task<PaymentsOrderCollectionResult> RecordCollectionAsync(Guid tenantId, Guid orderId, Guid actor,
        decimal amount, string key, string? reference, CancellationToken ct = default)
    {
        var existing = Ledger.FirstOrDefault(x => x.OrderId == orderId && x.Key == key);
        if (existing.Key is not null)
            return Task.FromResult(existing.Amount == amount
                ? new PaymentsOrderCollectionResult(true, null, null, 200, 0m)
                : new PaymentsOrderCollectionResult(false, "orders.idempotency_conflict", "conflict", 409, 0m));
        Ledger.Add((orderId, amount, key));
        var o = Orders[orderId];
        Orders[orderId] = o with { AmountPaid = o.AmountPaid + amount, PaymentStatus = "Paid" };
        return Task.FromResult(new PaymentsOrderCollectionResult(true, null, null, 200, 0m));
    }
}

public sealed class PaymentsCodTests : IDisposable
{
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly TestTenant _tenant = new();
    private readonly FakePerms _perms = new();
    private readonly FakeStatus _status = new();
    private readonly FakeOrders _orders = new();
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _branchId = Guid.NewGuid();
    private readonly Guid _actor = Guid.NewGuid();
    private PaymentsDbContext _db = null!;
    private PaymentsService _svc = null!;

    public PaymentsCodTests()
    {
        _conn.Open();
        _tenant.Id = _tenantId;
        var opts = new DbContextOptionsBuilder<PaymentsDbContext>().UseSqlite(_conn).Options;
        _db = new PaymentsDbContext(opts, _tenant);
        _db.Database.EnsureCreated();
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", _actor.ToString()) }, "test")) } };
        _svc = new PaymentsService(_db, _tenant, http, TimeProvider.System, _perms, _status, _orders);
    }
    public void Dispose() { _db.Dispose(); _conn.Dispose(); }

    private Guid AddOrder(string type = "Delivery", string status = "Confirmed", decimal total = 1000m, decimal paid = 0m, decimal refunded = 0m)
    {
        var id = Guid.NewGuid();
        _orders.Orders[id] = new PaymentsOrderFactsDto(id, _tenantId, _branchId, "DK-1", type, status,
            paid - refunded >= total ? "Paid" : "Unpaid", total, paid, refunded, "PKR", type == "Delivery" ? "CashOnDelivery" : "CashAtCounter");
        return id;
    }

    [Fact] public async Task Collect_ExactAmount_IdempotentReplay_SingleLedger()
    {
        var id = AddOrder();
        var r1 = await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1"));
        Assert.True(r1.IsSuccess); Assert.Equal(CodPaymentStatus.Collected, r1.Value!.Status);
        var r2 = await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1"));
        Assert.True(r2.IsSuccess); Assert.Equal(r1.Value.Id, r2.Value!.Id);
        Assert.Single(_orders.Ledger);
        Assert.True(await _svc.IsCollectedAsync(_tenantId, id));
    }
    [Fact] public async Task Collect_SameKeyDifferentAmount_Conflicts()
    {
        var id = AddOrder();
        Assert.True((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1"))).IsSuccess);
        var r = await _svc.CollectAsync(id, new CollectCodRequest(900m, "k1"));
        Assert.False(r.IsSuccess); Assert.Equal("payments.idempotency_conflict", r.Failure!.Code);
    }
    [Fact] public async Task Collect_SameKeyOnDifferentOrder_ConflictsBeforeLedger()
    {
        // P1 payload binding: the key is tenant-scoped. Reuse on another
        // order conflicts and no second ledger row is written.
        var first = AddOrder(); var second = AddOrder();
        Assert.True((await _svc.CollectAsync(first, new CollectCodRequest(1000m, "k1"))).IsSuccess);
        var r = await _svc.CollectAsync(second, new CollectCodRequest(1000m, "k1"));
        Assert.False(r.IsSuccess); Assert.Equal("payments.idempotency_conflict", r.Failure!.Code);
        Assert.Single(_orders.Ledger);
    }
    [Fact] public async Task Collect_SameKeyDifferentReference_Conflicts()
    {
        var id = AddOrder();
        Assert.True((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1", Reference: "rider-a"))).IsSuccess);
        var replay = await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1", Reference: "rider-a"));
        Assert.True(replay.IsSuccess);
        var changed = await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1", Reference: "rider-b"));
        Assert.False(changed.IsSuccess); Assert.Equal("payments.idempotency_conflict", changed.Failure!.Code);
        Assert.Single(_orders.Ledger);
    }
    [Fact] public async Task Collect_PartialOrOver_Refused()
    {
        var id = AddOrder();
        Assert.Equal("payments.invalid_amount", (await _svc.CollectAsync(id, new CollectCodRequest(500m, "a"))).Failure!.Code);
        Assert.Equal("payments.invalid_amount", (await _svc.CollectAsync(id, new CollectCodRequest(1500m, "b"))).Failure!.Code);
        Assert.Empty(_orders.Ledger);
    }
    [Fact] public async Task Collect_NonDelivery_RefusedNotCod()
    {
        var id = AddOrder(type: "Takeaway");
        var r = await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k"));
        Assert.False(r.IsSuccess); Assert.Equal("payments.not_cod", r.Failure!.Code);
        Assert.Equal("payments.not_cod", (await _svc.GetCodAsync(id)).Failure!.Code);
    }
    [Fact] public async Task Collect_AlreadyCollectedDifferentKey_Refused()
    {
        var id = AddOrder();
        Assert.True((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1"))).IsSuccess);
        Assert.Equal("payments.already_collected", (await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k2"))).Failure!.Code);
    }
    [Fact] public async Task Fail_ThenCollect_Succeeds()
    {
        var id = AddOrder();
        var f = await _svc.FailAsync(id, new FailCodRequest("Customer not home"));
        Assert.True(f.IsSuccess); Assert.Equal(CodPaymentStatus.Failed, f.Value!.Status);
        Assert.True((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k"))).IsSuccess);
    }
    [Fact] public async Task Get_MissingRow_SyntheticPending()
    {
        var id = AddOrder();
        var r = await _svc.GetCodAsync(id);
        Assert.True(r.IsSuccess); Assert.True(r.Value!.IsSynthetic);
        Assert.Equal(CodPaymentStatus.Pending, r.Value.Status); Assert.Equal(1000m, r.Value.ExpectedAmount);
        Assert.False(await _svc.IsCollectedAsync(_tenantId, id));
    }
    [Fact] public async Task Ensure_Idempotent_AndCancelVoids()
    {
        var id = AddOrder();
        var a = await _svc.EnsureCodAsync(id); var b = await _svc.EnsureCodAsync(id);
        Assert.True(a.IsSuccess && b.IsSuccess); Assert.Equal(a.Value!.Id, b.Value!.Id);
        await _svc.OnOrderCancelledAsync(_tenantId, id);
        var g = await _svc.GetCodAsync(id);
        Assert.Equal(CodPaymentStatus.Cancelled, g.Value!.Status);
        Assert.False((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k"))).IsSuccess);
    }
    [Fact] public async Task Collect_WithoutConfirmPermission_Forbidden()
    {
        var id = AddOrder();
        _perms.AllowAll = false; _perms.Allowed.Add("orders.view");
        var r = await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k"));
        Assert.False(r.IsSuccess); Assert.Equal(403, r.Failure!.HttpStatus);
    }
    [Fact] public async Task Ensure_ViewerOnly_Forbidden_CollectorAllowed()
    {
        // Ensure writes, so orders.view alone (Kitchen) is refused and
        // creates nothing; payments.confirm (Cashier/Manager/Waiter)
        // materialises the row. Reads stay orders.view.
        var id = AddOrder();
        _perms.AllowAll = false; _perms.Allowed.Add("orders.view");
        var denied = await _svc.EnsureCodAsync(id);
        Assert.False(denied.IsSuccess); Assert.Equal(403, denied.Failure!.HttpStatus);
        var read = await _svc.GetCodAsync(id);
        Assert.True(read.IsSuccess); Assert.True(read.Value!.IsSynthetic);

        _perms.Allowed.Add("payments.confirm");
        var ensured = await _svc.EnsureCodAsync(id);
        Assert.True(ensured.IsSuccess); Assert.False(ensured.Value!.IsSynthetic);
    }
    [Fact] public async Task TenantIsolation_OtherTenantOrderNotFound()
    {
        var id = AddOrder();
        _tenant.Id = Guid.NewGuid();
        var r = await _svc.GetCodAsync(id);
        Assert.False(r.IsSuccess);
    }
    [Fact] public async Task Purge_DeletesCodRows()
    {
        var id = AddOrder();
        Assert.True((await _svc.EnsureCodAsync(id)).IsSuccess);
        await ((ITenantDataPurge)_svc).PurgeTenantDataAsync(_tenantId);
        Assert.False(await _svc.IsCollectedAsync(_tenantId, id));
        var list = await _svc.ListCodAsync(null, null);
        Assert.True(list.IsSuccess); Assert.Empty(list.Value!);
    }
    [Fact] public async Task Collect_CancelledOrder_Refused()
    {
        var id = AddOrder(status: "Cancelled");
        Assert.False((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k"))).IsSuccess);
    }

    // ---- Review R3 H-3/M-2 ----
    [Fact] public async Task ZeroTotal_EnsureAutoCollects_AndIsCollected()
    {
        var id = AddOrder(total: 0m);
        Assert.True(await _svc.IsCollectedAsync(_tenantId, id)); // outstanding 0, no row
        var r = await _svc.EnsureCodAsync(id);
        Assert.True(r.IsSuccess); Assert.Equal(CodPaymentStatus.Collected, r.Value!.Status);
        Assert.Equal(0m, r.Value.ExpectedAmount); Assert.Equal(0m, r.Value.CollectedAmount);
        var c = await _svc.CollectAsync(id, new CollectCodRequest(0m, "zero-key"));
        Assert.True(c.IsSuccess); Assert.Equal(CodPaymentStatus.Collected, c.Value!.Status);
        Assert.Empty(_orders.Ledger); // no money row for a zero collection
    }
    [Fact] public async Task ZeroTotal_EnsureForOrder_MaterialisesCollected()
    {
        var id = AddOrder(total: 0m);
        await _svc.EnsureCodForOrderAsync(_tenantId, id, _branchId, 0m, "PKR");
        var g = await _svc.GetCodAsync(id);
        Assert.Equal(CodPaymentStatus.Collected, g.Value!.Status); Assert.False(g.Value.IsSynthetic);
    }
    [Fact] public async Task PaidWithoutRow_CollectHealsRegardlessOfKey()
    {
        // Crash-heal: cash recorded in Orders, Payments row never saved.
        var id = AddOrder(paid: 1000m);
        Assert.True(await _svc.IsCollectedAsync(_tenantId, id));
        var r = await _svc.CollectAsync(id, new CollectCodRequest(1000m, "brand-new-key"));
        Assert.True(r.IsSuccess); Assert.Equal(CodPaymentStatus.Collected, r.Value!.Status);
        Assert.Equal(1000m, r.Value.CollectedAmount); Assert.Empty(_orders.Ledger);
    }
    [Fact] public async Task PendingRow_OrderPaid_CollectHealsWithDifferentKey()
    {
        var id = AddOrder();
        Assert.True((await _svc.EnsureCodAsync(id)).IsSuccess);
        _orders.Orders[id] = _orders.Orders[id] with { AmountPaid = 1000m, PaymentStatus = "Paid" };
        var r = await _svc.CollectAsync(id, new CollectCodRequest(1000m, "other-key"));
        Assert.True(r.IsSuccess); Assert.Equal(CodPaymentStatus.Collected, r.Value!.Status);
        Assert.Empty(_orders.Ledger);
    }
    [Fact] public async Task PartialPriorPayment_ExpectedIsOutstanding()
    {
        var id = AddOrder(paid: 400m);
        var g = await _svc.GetCodAsync(id);
        Assert.Equal(600m, g.Value!.ExpectedAmount);
        var r = await _svc.CollectAsync(id, new CollectCodRequest(600m, "k"));
        Assert.True(r.IsSuccess);
        Assert.Equal(600m, r.Value!.ExpectedAmount); // not Total (M-2)
        Assert.Equal(600m, r.Value.CollectedAmount);
    }
    [Fact] public async Task RefundThenCollect_OutstandingReopens()
    {
        var id = AddOrder(paid: 1000m, refunded: 250m);
        Assert.False(await _svc.IsCollectedAsync(_tenantId, id));
        var r = await _svc.CollectAsync(id, new CollectCodRequest(250m, "k"));
        Assert.True(r.IsSuccess); Assert.Equal(250m, r.Value!.ExpectedAmount);
        Assert.Single(_orders.Ledger);
    }
    [Fact] public async Task Fail_IdempotentRepeat_FirstReasonStands()
    {
        var id = AddOrder();
        var f1 = await _svc.FailAsync(id, new FailCodRequest("Customer not home"));
        var f2 = await _svc.FailAsync(id, new FailCodRequest("Different reason"));
        Assert.True(f1.IsSuccess && f2.IsSuccess);
        Assert.Equal("Customer not home", f2.Value!.FailureReason);
        Assert.Equal(f1.Value!.ConcurrencyStamp, f2.Value.ConcurrencyStamp);
    }
    [Fact] public async Task Fail_CancelledOrPaidOrder_Refused()
    {
        var cancelled = AddOrder(status: "Cancelled");
        Assert.Equal("payments.invalid_transition",
            (await _svc.FailAsync(cancelled, new FailCodRequest("x"))).Failure!.Code);
        var paid = AddOrder(paid: 1000m);
        Assert.Equal("payments.already_collected",
            (await _svc.FailAsync(paid, new FailCodRequest("x"))).Failure!.Code);
    }
    [Fact] public async Task Ensure_RequiresFreshPermission()
    {
        var id = AddOrder();
        _perms.DenyFresh = true;
        var r = await _svc.EnsureCodAsync(id);
        Assert.False(r.IsSuccess); Assert.Equal(403, r.Failure!.HttpStatus);
        // Reads still work on the non-fresh permission.
        Assert.True((await _svc.GetCodAsync(id)).IsSuccess);
    }
    [Fact] public async Task List_ActiveOldestFirst_WithTruncationSignal()
    {
        for (var i = 0; i < 205; i++)
        {
            var id = AddOrder();
            await _svc.EnsureCodForOrderAsync(_tenantId, id, _branchId, 1000m, "PKR");
        }
        var page = await _svc.ListCodPageAsync(null, null);
        Assert.True(page.IsSuccess);
        Assert.Equal(205, page.Value!.Total);
        Assert.True(page.Value.Truncated);
        Assert.Equal(200, page.Value.Items.Count);
        Assert.All(page.Value.Items, x => Assert.Equal(CodPaymentStatus.Pending, x.Status));
    }
    [Fact] public async Task Get_CancelledNoRow_SyntheticCancelled()
    {
        var id = AddOrder(status: "Cancelled");
        var r = await _svc.GetCodAsync(id);
        Assert.Equal(CodPaymentStatus.Cancelled, r.Value!.Status);
    }

    // ---- L4 F-1: refund after COD collection ----
    [Fact] public async Task Collect_FullRefund_GateRefuses_RecollectNewKey_GatePasses()
    {
        var id = AddOrder();
        Assert.True((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1"))).IsSuccess);
        Assert.True(await _svc.IsCollectedAsync(_tenantId, id));

        // The refund lands in Orders (facts move); the hook reopens the row.
        _orders.Orders[id] = _orders.Orders[id] with
            { AmountRefunded = 1000m, PaymentStatus = "Refunded" };
        await _svc.OnOrderRefundedAsync(_tenantId, id);

        var g = await _svc.GetCodAsync(id);
        Assert.Equal(CodPaymentStatus.Pending, g.Value!.Status);
        Assert.Equal(1000m, g.Value.ExpectedAmount);
        Assert.Null(g.Value.CollectedAmount);
        Assert.False(await _svc.IsCollectedAsync(_tenantId, id));

        // Replaying the ORIGINAL collection key must not pretend the
        // refunded cash is held again — re-collection needs a new key.
        Assert.Equal("payments.idempotency_conflict",
            (await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1"))).Failure!.Code);

        var recollected = await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k2"));
        Assert.True(recollected.IsSuccess, recollected.Failure?.Code);
        Assert.Equal(CodPaymentStatus.Collected, recollected.Value!.Status);
        Assert.True(await _svc.IsCollectedAsync(_tenantId, id));
        Assert.Equal(2, _orders.Ledger.Count);
    }

    [Fact] public async Task Collect_PartialRefund_GateRefusesWithoutHook_RecollectOutstanding()
    {
        var id = AddOrder();
        Assert.True((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1"))).IsSuccess);

        // No refund hook: the gate itself reconciles (missed-hook heal).
        _orders.Orders[id] = _orders.Orders[id] with { AmountRefunded = 250m };
        Assert.False(await _svc.IsCollectedAsync(_tenantId, id));

        var g = await _svc.GetCodAsync(id);
        Assert.Equal(CodPaymentStatus.Pending, g.Value!.Status);
        Assert.Equal(250m, g.Value.ExpectedAmount);

        var recollected = await _svc.CollectAsync(id, new CollectCodRequest(250m, "k2"));
        Assert.True(recollected.IsSuccess, recollected.Failure?.Code);
        Assert.True(await _svc.IsCollectedAsync(_tenantId, id));
    }

    [Fact] public async Task RefundBeforeCollect_RowUnchanged_CollectStillWorks()
    {
        var id = AddOrder();
        Assert.True((await _svc.EnsureCodAsync(id)).IsSuccess);
        // Prepaid then fully refunded before any COD collection.
        _orders.Orders[id] = _orders.Orders[id] with
            { AmountPaid = 1000m, AmountRefunded = 1000m, PaymentStatus = "Refunded" };
        await _svc.OnOrderRefundedAsync(_tenantId, id);

        var g = await _svc.GetCodAsync(id);
        Assert.Equal(CodPaymentStatus.Pending, g.Value!.Status);
        Assert.Equal(1000m, g.Value.ExpectedAmount);
        Assert.False(await _svc.IsCollectedAsync(_tenantId, id));
        Assert.True((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k"))).IsSuccess);
        Assert.True(await _svc.IsCollectedAsync(_tenantId, id));
    }

    [Fact] public async Task RefundLeavingOrderNetPaid_CollectedRowStays()
    {
        var id = AddOrder();
        Assert.True((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1"))).IsSuccess);
        // Over-collection refunded back to exactly net-paid: nothing due.
        _orders.Orders[id] = _orders.Orders[id] with
            { AmountPaid = 1200m, AmountRefunded = 200m, PaymentStatus = "Paid" };
        await _svc.OnOrderRefundedAsync(_tenantId, id);

        Assert.True(await _svc.IsCollectedAsync(_tenantId, id));
        var g = await _svc.GetCodAsync(id);
        Assert.Equal(CodPaymentStatus.Collected, g.Value!.Status);
    }

    [Fact] public async Task Collect_RefundThenCancel_RowCancelled_NotCollectable()
    {
        var id = AddOrder();
        Assert.True((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1"))).IsSuccess);
        _orders.Orders[id] = _orders.Orders[id] with
            { AmountRefunded = 1000m, PaymentStatus = "Refunded", OrderStatus = "Cancelled" };
        await _svc.OnOrderCancelledAsync(_tenantId, id);

        var g = await _svc.GetCodAsync(id);
        Assert.Equal(CodPaymentStatus.Cancelled, g.Value!.Status);
        Assert.False(await _svc.IsCollectedAsync(_tenantId, id));
        Assert.False((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k2"))).IsSuccess);
    }

    [Fact] public async Task Collect_Refund_ThenFail_Succeeds()
    {
        var id = AddOrder();
        Assert.True((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k1"))).IsSuccess);
        _orders.Orders[id] = _orders.Orders[id] with
            { AmountRefunded = 1000m, PaymentStatus = "Refunded" };

        var f = await _svc.FailAsync(id, new FailCodRequest("Customer refused to pay again"));
        Assert.True(f.IsSuccess, f.Failure?.Code);
        Assert.Equal(CodPaymentStatus.Failed, f.Value!.Status);
        Assert.True((await _svc.CollectAsync(id, new CollectCodRequest(1000m, "k2"))).IsSuccess);
    }
}
