using CoreKit.Access.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Subscription.Contracts;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// BILL-04 composition-root adapters between Orders and
/// Subscription commission accrual (BILL-02 §4.1): Subscription
/// never references Orders contracts and Orders never references
/// Subscription contracts, so both ports are implemented here.
///
/// CommissionOrderFactsBridge implements Subscription's
/// consumer-owned ICommissionOrderFactsPort over Orders'
/// IOrderCommissionFactsReader. A missing reader leg throws —
/// callers treat facts as unavailable (sweep records LastError,
/// recovery refuses 503), never as an empty order.
///
/// OrderCompletionNotifierBridge implements Orders'
/// IOrderCompletionNotifier over Subscription's accrual processor.
/// It enters RLS system scope for the accrual write (the staff
/// request that completed the order runs in tenant scope, and
/// commission tables are system/platform-write by policy) and lets
/// failures propagate to OrderService's non-fatal wrapper — the
/// completion stands and the sweep heals.
///
/// BILL-05: the facts bridge also implements Subscription's
/// consumer-owned ICommissionRefundFactsPort over Orders'
/// IOrderCommissionRefundReader, and OrderRefundNotifierBridge
/// implements Orders' IOrderRefundNotifier over the processor's
/// refund leg — same system-scope + non-fatal posture.
/// </summary>
public sealed class CommissionOrderFactsBridge
    : ICommissionOrderFactsPort, ICommissionRefundFactsPort
{
    private readonly IOrderCommissionFactsReader? _reader;
    private readonly IOrderCommissionRefundReader? _refundReader;
    private readonly IRlsSystemScope? _rls;

    public CommissionOrderFactsBridge(IOrderCommissionFactsReader? reader = null,
        IRlsSystemScope? rls = null,
        IOrderCommissionRefundReader? refundReader = null)
    {
        _reader = reader;
        _rls = rls;
        _refundReader = refundReader;
    }

    public async Task<CommissionOrderFacts?> GetAsync(Guid orderId, CancellationToken ct = default)
    {
        if (_reader is null)
            throw new InvalidOperationException("Order commission facts reader is not registered.");
        using var _ = _rls?.EnterSystem();
        var facts = await _reader.GetCommissionFactsAsync(orderId, ct);
        return facts is null ? null : Map(facts);
    }

    public async Task<CommissionOrderFactsPage> ListCompletedAsync(
        DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
        CancellationToken ct = default)
    {
        if (_reader is null)
            throw new InvalidOperationException("Order commission facts reader is not registered.");
        using var _ = _rls?.EnterSystem();
        var page = await _reader.ListCompletedCommissionFactsAsync(
            fromUtc, afterCompletedAtUtc, afterOrderId, take, ct);
        // History position passes through untouched: it is the
        // sweep's paging/cursor truth, purged rows included.
        return new CommissionOrderFactsPage(page.Rows.Select(Map).ToList(),
            page.LastCompletedAtUtc, page.LastOrderId, page.HistoryCount);
    }

    public async Task<CommissionOrderFactsPage> ListCompletedForTenantAsync(
        Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
        DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
        CancellationToken ct = default)
    {
        if (_reader is null)
            throw new InvalidOperationException("Order commission facts reader is not registered.");
        using var _ = _rls?.EnterSystem();
        var page = await _reader.ListCompletedCommissionFactsForTenantAsync(
            tenantId, fromUtc, toUtcExclusive, afterCompletedAtUtc, afterOrderId,
            take, ct);
        return new CommissionOrderFactsPage(page.Rows.Select(Map).ToList(),
            page.LastCompletedAtUtc, page.LastOrderId, page.HistoryCount);
    }

    public async Task<IReadOnlyList<CommissionRefundFacts>> GetForOrderAsync(
        Guid orderId, CancellationToken ct = default)
    {
        if (_refundReader is null)
            throw new InvalidOperationException("Order commission refund reader is not registered.");
        using var _ = _rls?.EnterSystem();
        var rows = await _refundReader.GetCommissionRefundsForOrderAsync(orderId, ct);
        return rows.Select(MapRefund).ToList();
    }

    public async Task<CommissionRefundFactsPage> ListRefundsAsync(
        DateTime fromUtc, DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
        int take, CancellationToken ct = default)
    {
        if (_refundReader is null)
            throw new InvalidOperationException("Order commission refund reader is not registered.");
        using var _ = _rls?.EnterSystem();
        var page = await _refundReader.ListCommissionRefundsAsync(
            fromUtc, afterRefundedAtUtc, afterOrderPaymentId, take, ct);
        return new CommissionRefundFactsPage(page.Rows.Select(MapRefund).ToList(),
            page.LastRefundedAtUtc, page.LastOrderPaymentId, page.RowCount);
    }

    public async Task<CommissionRefundFactsPage> ListRefundsForTenantAsync(
        Guid tenantId, DateTime fromUtc,
        DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
        int take, CancellationToken ct = default)
    {
        if (_refundReader is null)
            throw new InvalidOperationException("Order commission refund reader is not registered.");
        using var _ = _rls?.EnterSystem();
        var page = await _refundReader.ListCommissionRefundsForTenantAsync(
            tenantId, fromUtc, afterRefundedAtUtc, afterOrderPaymentId, take, ct);
        return new CommissionRefundFactsPage(page.Rows.Select(MapRefund).ToList(),
            page.LastRefundedAtUtc, page.LastOrderPaymentId, page.RowCount);
    }

    private static CommissionRefundFacts MapRefund(OrderCommissionRefundDto facts) => new(
        facts.OrderPaymentId, facts.OrderId, facts.TenantId, facts.BranchId,
        facts.RefundedAmount, facts.CumulativeRefunded, facts.RefundedAtUtc,
        facts.OrderTotal, facts.Currency, facts.CompletedAtUtc);

    private static CommissionOrderFacts Map(OrderCommissionFactsDto facts) => new(
        facts.OrderId, facts.TenantId, facts.StoreId, facts.BranchId, facts.OrderNumber,
        facts.Channel, facts.OrderType, facts.Total, facts.Currency, facts.CompletedAtUtc);
}

public sealed class OrderCompletionNotifierBridge : IOrderCompletionNotifier
{
    private readonly ICommissionAccrualProcessor? _processor;
    private readonly IRlsSystemScope? _rls;

    public OrderCompletionNotifierBridge(ICommissionAccrualProcessor? processor = null,
        IRlsSystemScope? rls = null)
    {
        _processor = processor;
        _rls = rls;
    }

    public async Task OnOrderCompletedAsync(Guid tenantId, Guid orderId,
        DateTime completedAtUtc, CancellationToken ct = default)
    {
        if (_processor is null) return;
        using var _ = _rls?.EnterSystem();
        await _processor.ProcessOrderAsync(tenantId, orderId, completedAtUtc, ct);
    }
}

public sealed class OrderRefundNotifierBridge : IOrderRefundNotifier
{
    private readonly ICommissionAccrualProcessor? _processor;
    private readonly IRlsSystemScope? _rls;

    public OrderRefundNotifierBridge(ICommissionAccrualProcessor? processor = null,
        IRlsSystemScope? rls = null)
    {
        _processor = processor;
        _rls = rls;
    }

    public async Task OnOrderRefundedAsync(Guid tenantId, Guid orderId,
        Guid orderPaymentId, CancellationToken ct = default)
    {
        if (_processor is null) return;
        using var _ = _rls?.EnterSystem();
        await _processor.ProcessRefundsAsync(tenantId, orderId, orderPaymentId, ct);
    }
}
