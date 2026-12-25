using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>
/// Trusted commission facts read for Subscription's accrual
/// (BILL-04, D-174). Separate from OrderService on purpose (the
/// OrderPaymentFactsReader discipline): OrderService calls the
/// completion notifier port, whose adapter reads these facts — one
/// class behind both would be a DI cycle. Completion instant is
/// the earliest ToStatus=Completed status-history row (Completed
/// is terminal, so there is exactly one in practice; earliest is
/// the defensive read). Explicit ids, IgnoreQueryFilters with the
/// id/keyset predicate as the scope — trusted system caller only,
/// the Integration adapter enters RLS system scope.
/// </summary>
public sealed class OrderCommissionFactsReader
    : IOrderCommissionFactsReader, IOrderCommissionRefundReader
{
    private readonly OrdersDbContext _db;

    public OrderCommissionFactsReader(OrdersDbContext db) => _db = db;

    public async Task<OrderCommissionFactsDto?> GetCommissionFactsAsync(
        Guid orderId, CancellationToken ct = default)
    {
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == orderId, ct);
        if (order is null) return null;
        var completedAt = await _db.OrderStatusHistory.AsNoTracking()
            .Where(x => x.OrderId == orderId
                && x.Kind == OrderHistoryKind.Status
                && x.ToStatus == OrderStatus.Completed)
            .OrderBy(x => x.CreatedAtUtc)
            .Select(x => (DateTime?)x.CreatedAtUtc)
            .FirstOrDefaultAsync(ct);
        return new OrderCommissionFactsDto(order.Id, order.TenantId, order.StoreId,
            order.BranchId, order.OrderNumber, order.Channel.ToString(),
            order.OrderType.ToString(), order.Total, order.Currency, completedAt);
    }

    public async Task<OrderCommissionFactsPageDto> ListCompletedCommissionFactsAsync(
        DateTime fromUtc, DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
        CancellationToken ct = default)
    {
        take = Math.Clamp(take, 1, 500);
        var history = _db.OrderStatusHistory.AsNoTracking()
            .Where(x => x.Kind == OrderHistoryKind.Status
                && x.ToStatus == OrderStatus.Completed
                && x.CreatedAtUtc >= fromUtc);
        if (afterCompletedAtUtc is { } afterTs && afterOrderId is { } afterId)
        {
            // Keyset (CompletedAtUtc, OrderId): the sweep cursor.
            // Guid comparison and ordering use the same provider
            // semantics on both sides of the predicate (uuid order
            // on PostgreSQL, equivalent text order on SQLite).
            history = history.Where(x => x.CreatedAtUtc > afterTs
                || (x.CreatedAtUtc == afterTs && x.OrderId.CompareTo(afterId) > 0));
        }
        var completions = await history
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.OrderId)
            .Take(take)
            .Select(x => new { x.OrderId, x.CreatedAtUtc })
            .ToListAsync(ct);
        if (completions.Count == 0)
            return new OrderCommissionFactsPageDto(
                Array.Empty<OrderCommissionFactsDto>(), null, null, 0);

        // The page position is the last HISTORY row, purged or not:
        // paging/cursor advance never depend on how many orders
        // still exist, so a head of >= take purged completions is
        // consumed in one page instead of stalling the sweep.
        var last = completions[^1];
        var orderIds = completions.Select(x => x.OrderId).Distinct().ToList();
        var orders = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Where(x => orderIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, ct);
        var rows = new List<OrderCommissionFactsDto>(completions.Count);
        var seen = new HashSet<Guid>();
        foreach (var completion in completions)
        {
            // A history row whose order vanished (purge) yields no
            // facts — identity without money cannot accrue — but
            // its position above still advances the cursor. A
            // duplicate completion row for one order yields facts
            // once, at the earliest position in the page.
            if (!seen.Add(completion.OrderId)) continue;
            if (!orders.TryGetValue(completion.OrderId, out var order)) continue;
            rows.Add(new OrderCommissionFactsDto(order.Id, order.TenantId, order.StoreId,
                order.BranchId, order.OrderNumber, order.Channel.ToString(),
                order.OrderType.ToString(), order.Total, order.Currency,
                completion.CreatedAtUtc));
        }
        return new OrderCommissionFactsPageDto(
            rows, last.CreatedAtUtc, last.OrderId, completions.Count);
    }

    public async Task<IReadOnlyList<OrderCommissionRefundDto>>
        GetCommissionRefundsForOrderAsync(Guid orderId, CancellationToken ct = default)
    {
        var refunds = await _db.OrderPayments.AsNoTracking()
            .Where(x => x.OrderId == orderId && x.Status == PaymentStatus.Refunded)
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.OrderId, x.Amount, x.CreatedAtUtc })
            .ToListAsync(ct);
        if (refunds.Count == 0) return Array.Empty<OrderCommissionRefundDto>();
        var order = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == orderId, ct);
        var completedAt = order is null ? null : await CompletedAtAsync(orderId, ct);
        return refunds.Select(r => MapRefund(r.Id, r.OrderId, r.Amount, r.CreatedAtUtc,
            order, completedAt)).ToList();
    }

    public async Task<OrderCommissionRefundPageDto> ListCommissionRefundsAsync(
        DateTime fromUtc, DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
        int take, CancellationToken ct = default)
    {
        take = Math.Clamp(take, 1, 500);
        var query = _db.OrderPayments.AsNoTracking()
            .Where(x => x.Status == PaymentStatus.Refunded && x.CreatedAtUtc >= fromUtc);
        if (afterRefundedAtUtc is { } afterTs && afterOrderPaymentId is { } afterId)
        {
            // Keyset (RefundedAtUtc, OrderPaymentId): the sweep
            // cursor, same provider uuid-order semantics as the
            // completion stream.
            query = query.Where(x => x.CreatedAtUtc > afterTs
                || (x.CreatedAtUtc == afterTs && x.Id.CompareTo(afterId) > 0));
        }
        var refunds = await query
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Take(take)
            .Select(x => new { x.Id, x.OrderId, x.Amount, x.CreatedAtUtc })
            .ToListAsync(ct);
        if (refunds.Count == 0)
            return new OrderCommissionRefundPageDto(
                Array.Empty<OrderCommissionRefundDto>(), null, null, 0);

        var last = refunds[^1];
        var orderIds = refunds.Select(x => x.OrderId).Distinct().ToList();
        var orders = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .Where(x => orderIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, ct);
        // Earliest completion instant per order in the page, one
        // grouped read over the completion history.
        var completions = await _db.OrderStatusHistory.AsNoTracking()
            .Where(x => orderIds.Contains(x.OrderId)
                && x.Kind == OrderHistoryKind.Status
                && x.ToStatus == OrderStatus.Completed)
            .GroupBy(x => x.OrderId)
            .Select(g => new { OrderId = g.Key, CompletedAtUtc = g.Min(x => x.CreatedAtUtc) })
            .ToDictionaryAsync(x => x.OrderId, x => (DateTime?)x.CompletedAtUtc, ct);
        var rows = refunds.Select(r => MapRefund(r.Id, r.OrderId, r.Amount, r.CreatedAtUtc,
            orders.GetValueOrDefault(r.OrderId),
            completions.GetValueOrDefault(r.OrderId))).ToList();
        return new OrderCommissionRefundPageDto(rows, last.CreatedAtUtc, last.Id, refunds.Count);
    }

    public async Task<OrderCommissionFactsPageDto>
        ListCompletedCommissionFactsForTenantAsync(
            Guid tenantId, DateTime fromUtc, DateTime toUtcExclusive,
            DateTime? afterCompletedAtUtc, Guid? afterOrderId, int take,
            CancellationToken ct = default)
    {
        take = Math.Clamp(take, 1, 500);
        // Tenant drain leg: completion history joined to the
        // tenant's orders (a purged order's history cannot be
        // tenant-attributed and cannot accrue; the global sweep
        // stream still consumes its position).
        var history = _db.OrderStatusHistory.AsNoTracking()
            .Where(x => x.Kind == OrderHistoryKind.Status
                && x.ToStatus == OrderStatus.Completed
                && x.CreatedAtUtc >= fromUtc && x.CreatedAtUtc < toUtcExclusive)
            .Join(_db.Orders.IgnoreQueryFilters().AsNoTracking()
                    .Where(o => o.TenantId == tenantId),
                h => h.OrderId, o => o.Id,
                (h, o) => new { h.OrderId, h.CreatedAtUtc, Order = o });
        if (afterCompletedAtUtc is { } afterTs && afterOrderId is { } afterId)
            history = history.Where(x => x.CreatedAtUtc > afterTs
                || (x.CreatedAtUtc == afterTs && x.OrderId.CompareTo(afterId) > 0));
        var completions = await history
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.OrderId)
            .Take(take).ToListAsync(ct);
        if (completions.Count == 0)
            return new OrderCommissionFactsPageDto(
                Array.Empty<OrderCommissionFactsDto>(), null, null, 0);
        var last = completions[^1];
        var rows = new List<OrderCommissionFactsDto>(completions.Count);
        var seen = new HashSet<Guid>();
        foreach (var completion in completions)
        {
            if (!seen.Add(completion.OrderId)) continue;
            var order = completion.Order;
            rows.Add(new OrderCommissionFactsDto(order.Id, order.TenantId, order.StoreId,
                order.BranchId, order.OrderNumber, order.Channel.ToString(),
                order.OrderType.ToString(), order.Total, order.Currency,
                completion.CreatedAtUtc));
        }
        return new OrderCommissionFactsPageDto(
            rows, last.CreatedAtUtc, last.OrderId, completions.Count);
    }

    public async Task<OrderCommissionRefundPageDto> ListCommissionRefundsForTenantAsync(
        Guid tenantId, DateTime fromUtc,
        DateTime? afterRefundedAtUtc, Guid? afterOrderPaymentId,
        int take, CancellationToken ct = default)
    {
        take = Math.Clamp(take, 1, 500);
        var query = _db.OrderPayments.AsNoTracking()
            .Where(x => x.Status == PaymentStatus.Refunded && x.CreatedAtUtc >= fromUtc)
            .Join(_db.Orders.IgnoreQueryFilters().AsNoTracking()
                    .Where(o => o.TenantId == tenantId),
                p => p.OrderId, o => o.Id,
                (p, o) => new
                {
                    p.Id, p.OrderId, p.Amount, p.CreatedAtUtc, Order = o,
                });
        if (afterRefundedAtUtc is { } afterTs && afterOrderPaymentId is { } afterId)
            query = query.Where(x => x.CreatedAtUtc > afterTs
                || (x.CreatedAtUtc == afterTs && x.Id.CompareTo(afterId) > 0));
        var refunds = await query
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Take(take).ToListAsync(ct);
        if (refunds.Count == 0)
            return new OrderCommissionRefundPageDto(
                Array.Empty<OrderCommissionRefundDto>(), null, null, 0);
        var last = refunds[^1];
        var orderIds = refunds.Select(x => x.OrderId).Distinct().ToList();
        var completions = await _db.OrderStatusHistory.AsNoTracking()
            .Where(x => orderIds.Contains(x.OrderId)
                && x.Kind == OrderHistoryKind.Status
                && x.ToStatus == OrderStatus.Completed)
            .GroupBy(x => x.OrderId)
            .Select(g => new { OrderId = g.Key, CompletedAtUtc = g.Min(x => x.CreatedAtUtc) })
            .ToDictionaryAsync(x => x.OrderId, x => (DateTime?)x.CompletedAtUtc, ct);
        var rows = refunds.Select(r => MapRefund(r.Id, r.OrderId, r.Amount,
            r.CreatedAtUtc, r.Order,
            completions.GetValueOrDefault(r.OrderId))).ToList();
        return new OrderCommissionRefundPageDto(rows, last.CreatedAtUtc, last.Id,
            refunds.Count);
    }

    private async Task<DateTime?> CompletedAtAsync(Guid orderId, CancellationToken ct)
        => await _db.OrderStatusHistory.AsNoTracking()
            .Where(x => x.OrderId == orderId
                && x.Kind == OrderHistoryKind.Status
                && x.ToStatus == OrderStatus.Completed)
            .OrderBy(x => x.CreatedAtUtc)
            .Select(x => (DateTime?)x.CreatedAtUtc)
            .FirstOrDefaultAsync(ct);

    private static OrderCommissionRefundDto MapRefund(Guid paymentId, Guid orderId,
        decimal amount, DateTime refundedAtUtc, Domain.Order? order, DateTime? completedAt)
        => new(paymentId, orderId, order?.TenantId, order?.BranchId, amount,
            order?.AmountRefunded ?? 0m, refundedAtUtc,
            order?.Total, order?.Currency, completedAt);
}
