using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>Trusted payment-facts read + COD collection recording for the
/// Payments module (D-149). Separate from OrderService on purpose (the
/// OrderDeliveryFactsReader discipline): OrderService composes COD state
/// through IOrderCodLifecyclePort, whose adapter reads these facts — one
/// class behind both would be a DI cycle. Explicit tenant; missing = null.
/// RecordCodCollectionAsync runs only after Payments' fresh
/// payments.confirm guard; it still re-validates every money rule here so
/// no caller can ledger cash against a non-delivery, terminal, or
/// already-paid order, or a partial/over amount.</summary>
public sealed class OrderPaymentFactsReader : IOrderPaymentFactsReader
{
    private readonly OrdersDbContext _db;
    private readonly TimeProvider _time;

    public OrderPaymentFactsReader(OrdersDbContext db, TimeProvider? time = null)
    {
        _db = db;
        _time = time ?? TimeProvider.System;
    }

    public async Task<OrderPaymentFactsDto?> GetPaymentFactsAsync(
        Guid tenantId, Guid orderId, CancellationToken ct = default)
    {
        var o = await _db.Orders.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == orderId, ct);
        return o is null ? null : new OrderPaymentFactsDto(
            o.Id, o.TenantId, o.BranchId, o.OrderNumber, o.OrderType, o.OrderStatus,
            o.PaymentStatus, o.Total, o.AmountPaid, o.AmountRefunded, o.Currency,
            o.PaymentIntent);
    }

    public async Task<OrderCodCollectionResult> RecordCodCollectionAsync(
        Guid tenantId, Guid orderId, Guid actorUserId, decimal amount,
        string idempotencyKey, string? reference, CancellationToken ct = default)
    {
        static OrderCodCollectionResult Fail(string code, string message, int status, decimal outstanding = 0m)
            => new(false, code, message, status, outstanding);

        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 120)
            return Fail("payments.validation", "An idempotency key is required (at most 120 characters).", 400);
        if (amount <= 0 || decimal.Round(amount, 2) != amount)
            return Fail("payments.invalid_amount", "The collected amount must be a positive amount with at most two decimal places.", 400);

        var order = await _db.Orders.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == orderId, ct);
        if (order is null)
            return Fail("payments.not_found", "The order was not found.", 404);

        var existing = await _db.OrderPayments.AsNoTracking()
            .FirstOrDefaultAsync(x => x.OrderId == orderId && x.IdempotencyKey == idempotencyKey, ct);
        var outstanding = order.Total - (order.AmountPaid - order.AmountRefunded);
        if (existing is not null)
        {
            var same = existing.Status == PaymentStatus.Paid
                && existing.Method == OrderPaymentMethod.Cash
                && existing.Amount == amount
                && string.Equals(existing.Reference,
                    string.IsNullOrWhiteSpace(reference) ? null : reference.Trim(),
                    StringComparison.Ordinal);
            return same
                ? new OrderCodCollectionResult(true, null, null, 200, outstanding)
                : Fail("payments.idempotency_conflict",
                    "Idempotency key was already used with different collection details.", 409, outstanding);
        }
        if (order.OrderType != OrderType.Delivery)
            return Fail("payments.not_cod",
                "Cash on delivery applies to delivery orders only; this order settles at the counter.", 409, outstanding);
        if (order.OrderStatus is OrderStatus.Cancelled or OrderStatus.Rejected)
            return Fail("payments.invalid_transition",
                "Cash cannot be collected against a cancelled or rejected order.", 409, outstanding);
        if (outstanding <= 0)
            return Fail("payments.already_collected", "This order has already been paid in full.", 409, 0m);
        if (amount != outstanding)
            return Fail("payments.invalid_amount",
                "Collect the full outstanding balance; partial cash collection is not supported.", 400, outstanding);

        _db.OrderPayments.Add(new OrderPayment
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            Method = OrderPaymentMethod.Cash,
            Amount = amount,
            Status = PaymentStatus.Paid,
            RecordedByUserId = actorUserId,
            Reference = string.IsNullOrWhiteSpace(reference) ? null : reference.Trim(),
            IdempotencyKey = idempotencyKey,
            CreatedAtUtc = _time.GetUtcNow().UtcDateTime,
        });
        order.AmountPaid += amount;
        order.PaymentStatus = PaymentStatus.Paid;
        order.UpdatedAtUtc = _time.GetUtcNow().UtcDateTime;
        order.ConcurrencyStamp = Guid.NewGuid();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail("payments.concurrency_conflict",
                "The order was changed by someone else; reload and retry.", 409, outstanding);
        }
        catch (DbUpdateException ex) when (OrderService.IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            var winner = await _db.OrderPayments.AsNoTracking()
                .FirstOrDefaultAsync(x => x.OrderId == orderId && x.IdempotencyKey == idempotencyKey, ct);
            if (winner is not null && winner.Status == PaymentStatus.Paid
                && winner.Method == OrderPaymentMethod.Cash && winner.Amount == amount)
                return new OrderCodCollectionResult(true, null, null, 200, 0m);
            throw;
        }
        return new OrderCodCollectionResult(true, null, null, 200, 0m);
    }
}
