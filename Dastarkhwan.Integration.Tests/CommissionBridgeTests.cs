using CoreKit.Access.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Subscription.Contracts;
using Dastarkhwan.Integration.Membership;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// BILL-04/BILL-05 commission bridge + DI leg (review P3): the
/// Integration adapters are the only place Orders and Subscription
/// contracts meet, so their mapping, fail-closed missing-leg
/// posture, RLS system-scope entry and DI registration are pinned
/// here. Money behaviour lives in Subscription tests/PG; this
/// class proves the composition seam carries facts faithfully —
/// including purged-order null legs and sweep page positions —
/// and that a missing reader throws (facts unavailable) instead
/// of returning an empty page the sweep would cursor past.
/// </summary>
public sealed class CommissionBridgeTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid OrderId = Guid.NewGuid();
    private static readonly Guid PaymentId = Guid.NewGuid();
    private static readonly DateTime CompletedAt =
        new(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime RefundedAt =
        new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task FactsBridge_MapsOrderAndRefundFacts_PagePositionsPassThrough()
    {
        var rls = new FakeRls();
        var bridge = new CommissionOrderFactsBridge(
            new FakeFactsReader(), rls, new FakeRefundReader());

        var facts = await bridge.GetAsync(OrderId);
        Assert.NotNull(facts);
        Assert.Equal(OrderId, facts!.OrderId);
        Assert.Equal(TenantId, facts.TenantId);
        Assert.Equal(999m, facts.Total);
        Assert.Equal("PKR", facts.Currency);
        Assert.Equal(CompletedAt, facts.CompletedAtUtc);

        var page = await bridge.ListCompletedAsync(
            CompletedAt.AddDays(-1), null, null, 200);
        Assert.Single(page.Rows);
        Assert.Equal(CompletedAt, page.LastCompletedAtUtc);
        Assert.Equal(OrderId, page.LastOrderId);
        Assert.Equal(3, page.HistoryCount); // purged rows counted

        var refunds = await bridge.GetForOrderAsync(OrderId);
        var refund = Assert.Single(refunds);
        Assert.Equal(PaymentId, refund.OrderPaymentId);
        Assert.Equal(333m, refund.RefundedAmount);
        Assert.Equal(666m, refund.CumulativeRefunded);
        Assert.Equal(999m, refund.OrderTotal);
        Assert.Equal(CompletedAt, refund.CompletedAtUtc);

        var refundPage = await bridge.ListRefundsAsync(
            RefundedAt.AddDays(-7), null, null, 200);
        Assert.Single(refundPage.Rows);
        Assert.Equal(RefundedAt, refundPage.LastRefundedAtUtc);
        Assert.Equal(PaymentId, refundPage.LastOrderPaymentId);
        Assert.Equal(2, refundPage.RowCount);

        // Every leg entered system scope and disposed it.
        Assert.Equal(4, rls.Entered);
        Assert.Equal(4, rls.Disposed);
    }

    [Fact]
    public async Task FactsBridge_PurgedOrderRefund_NullLegsSurviveMapping()
    {
        var bridge = new CommissionOrderFactsBridge(
            refundReader: new FakeRefundReader(purged: true));
        var refund = Assert.Single(await bridge.GetForOrderAsync(OrderId));
        Assert.Null(refund.TenantId);
        Assert.Null(refund.BranchId);
        Assert.Null(refund.OrderTotal);
        Assert.Null(refund.Currency);
        Assert.Null(refund.CompletedAtUtc);
        Assert.Equal(333m, refund.RefundedAmount);
    }

    [Fact]
    public async Task FactsBridge_MissingReaders_ThrowNeverEmpty()
    {
        var bridge = new CommissionOrderFactsBridge();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => bridge.GetAsync(OrderId));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => bridge.ListCompletedAsync(CompletedAt, null, null, 10));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => bridge.GetForOrderAsync(OrderId));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => bridge.ListRefundsAsync(RefundedAt, null, null, 10));
    }

    [Fact]
    public async Task NotifierBridges_DelegateInsideSystemScope_MissingProcessorNoOp()
    {
        var processor = new FakeProcessor();
        var rls = new FakeRls();
        await new OrderCompletionNotifierBridge(processor, rls)
            .OnOrderCompletedAsync(TenantId, OrderId, CompletedAt);
        await new OrderRefundNotifierBridge(processor, rls)
            .OnOrderRefundedAsync(TenantId, OrderId, PaymentId);
        Assert.Equal((TenantId, OrderId, (DateTime?)CompletedAt), processor.Completed);
        Assert.Equal((TenantId, OrderId, (Guid?)PaymentId), processor.Refunded);
        Assert.Equal(2, rls.Entered);
        Assert.Equal(2, rls.Disposed);

        // Partial composition: no processor = silent no-op (the
        // sweep heals once composition supplies it), never a throw
        // into the order/refund request path.
        await new OrderCompletionNotifierBridge()
            .OnOrderCompletedAsync(TenantId, OrderId, CompletedAt);
        await new OrderRefundNotifierBridge()
            .OnOrderRefundedAsync(TenantId, OrderId, PaymentId);
    }

    [Fact]
    public async Task Di_RegistersAllFourCommissionPorts_ResolvableWithLegs()
    {
        var processor = new FakeProcessor();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<IOrderCommissionFactsReader>(_ => new FakeFactsReader());
        services.AddScoped<IOrderCommissionRefundReader>(_ => new FakeRefundReader());
        services.AddScoped<ICommissionAccrualProcessor>(_ => processor);
        services.AddScoped<IRlsSystemScope>(_ => new FakeRls());
        services.AddDastarkhwanIntegration();

        foreach (var port in new[]
                 {
                     typeof(ICommissionOrderFactsPort),
                     typeof(ICommissionRefundFactsPort),
                     typeof(IOrderCompletionNotifier),
                     typeof(IOrderRefundNotifier),
                 })
        {
            var descriptor = Assert.Single(services, d => d.ServiceType == port);
            Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
        }

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        Assert.IsType<CommissionOrderFactsBridge>(
            sp.GetRequiredService<ICommissionOrderFactsPort>());
        Assert.IsType<CommissionOrderFactsBridge>(
            sp.GetRequiredService<ICommissionRefundFactsPort>());
        Assert.IsType<OrderCompletionNotifierBridge>(
            sp.GetRequiredService<IOrderCompletionNotifier>());
        var refundNotifier = Assert.IsType<OrderRefundNotifierBridge>(
            sp.GetRequiredService<IOrderRefundNotifier>());

        // The resolved refund notifier reaches the processor leg.
        await refundNotifier.OnOrderRefundedAsync(TenantId, OrderId, PaymentId);
        Assert.Equal((TenantId, OrderId, (Guid?)PaymentId), processor.Refunded);

        // The resolved refund-facts port reaches the Orders reader.
        var refunds = await sp.GetRequiredService<ICommissionRefundFactsPort>()
            .GetForOrderAsync(OrderId);
        Assert.Single(refunds);
    }

    private sealed class FakeRls : IRlsSystemScope
    {
        public int Entered;
        public int Disposed;
        public IDisposable EnterSystem()
        {
            Entered++;
            return new Scope(this);
        }
        private sealed class Scope(FakeRls owner) : IDisposable
        {
            public void Dispose() => owner.Disposed++;
        }
    }

    private sealed class FakeFactsReader : IOrderCommissionFactsReader
    {
        private static OrderCommissionFactsDto Facts() => new(
            OrderId, TenantId, Guid.NewGuid(), Guid.NewGuid(),
            "DK-1", "Staff", "Takeaway", 999m, "PKR", CompletedAt);

        public Task<OrderCommissionFactsDto?> GetCommissionFactsAsync(
            Guid orderId, CancellationToken ct = default)
            => Task.FromResult<OrderCommissionFactsDto?>(Facts());

        public Task<OrderCommissionFactsPageDto> ListCompletedCommissionFactsAsync(
            DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId,
            int take, CancellationToken ct = default)
            => Task.FromResult(new OrderCommissionFactsPageDto(
                new[] { Facts() }, CompletedAt, OrderId, HistoryCount: 3));

        public Task<OrderCommissionFactsPageDto>
            ListCompletedCommissionFactsForTenantAsync(
                Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
                DateTime? afterCompletedAtUtc, Guid? afterOrderId,
                int take, CancellationToken ct = default)
            => Task.FromResult(new OrderCommissionFactsPageDto(
                tenantId == TenantId ? new[] { Facts() }
                    : Array.Empty<OrderCommissionFactsDto>(),
                CompletedAt, OrderId, HistoryCount: 1));
    }

    private sealed class FakeRefundReader(bool purged = false)
        : IOrderCommissionRefundReader
    {
        private OrderCommissionRefundDto Refund() => purged
            ? new OrderCommissionRefundDto(PaymentId, OrderId, null, null,
                333m, 333m, RefundedAt, null, null, null)
            : new OrderCommissionRefundDto(PaymentId, OrderId, TenantId,
                Guid.NewGuid(), 333m, 666m, RefundedAt, 999m, "PKR", CompletedAt);

        public Task<IReadOnlyList<OrderCommissionRefundDto>>
            GetCommissionRefundsForOrderAsync(Guid orderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<OrderCommissionRefundDto>>(
                new[] { Refund() });

        public Task<OrderCommissionRefundPageDto> ListCommissionRefundsAsync(
            DateTime fromUtc, DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
            int take, CancellationToken ct = default)
            => Task.FromResult(new OrderCommissionRefundPageDto(
                new[] { Refund() }, RefundedAt, PaymentId, RowCount: 2));

        public Task<OrderCommissionRefundPageDto> ListCommissionRefundsForTenantAsync(
            Guid tenantId, DateTime fromUtc,
            DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
            int take, CancellationToken ct = default)
            => Task.FromResult(new OrderCommissionRefundPageDto(
                tenantId == TenantId ? new[] { Refund() }
                    : Array.Empty<OrderCommissionRefundDto>(),
                RefundedAt, PaymentId, RowCount: 1));
    }

    private sealed class FakeProcessor : ICommissionAccrualProcessor
    {
        public (Guid, Guid, DateTime?)? Completed;
        public (Guid, Guid, Guid?)? Refunded;

        public Task<CommissionProcessingResult> ProcessOrderAsync(
            Guid tenantId, Guid orderId, DateTime? completedAtUtc,
            CancellationToken ct = default)
        {
            Completed = (tenantId, orderId, completedAtUtc);
            return Task.FromResult(new CommissionProcessingResult("Accrued", null, null));
        }

        public Task<IReadOnlyList<CommissionRefundResult>> ProcessRefundsAsync(
            Guid tenantId, Guid orderId, Guid? orderPaymentId = null,
            CancellationToken ct = default)
        {
            Refunded = (tenantId, orderId, orderPaymentId);
            return Task.FromResult<IReadOnlyList<CommissionRefundResult>>(
                new[] { new CommissionRefundResult("ReversalRecorded", null, 8.33m) });
        }

        public Task<CommissionSweepResult> SweepAsync(CancellationToken ct = default)
            => Task.FromResult(new CommissionSweepResult(0, 0, 0, 0, 0, 0, 0));
    }
}
