using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Orders.Services;

/// <summary>MVP-17 order correction — smallest amendment path (recorded
/// default in place of the owner scope ruling): contact/address + line
/// quantities, only while Pending/Confirmed/Preparing and nothing has
/// been collected. Reason mandatory; before/after in the history stream
/// (Kind=Amendment, actor stamped); totals recalculated server-side from
/// the frozen snapshot prices — the client never supplies money. Paid/
/// collected, Ready and terminal orders refuse: cancel + recreate (with
/// refund first where money moved) remains their path. Kitchen sees the
/// amended lines on its next poll; the amendment history row is the
/// changed-lines highlight record on detail.
///
/// Validation discipline: EVERYTHING is validated and composed on
/// proposed values before any tracked entity is mutated, mirroring the
/// placement rules for the fields being corrected (name required
/// ≤160, phone a Pakistani mobile stored normalized, delivery address
/// required on a delivery order, address/instructions ≤1000, composed
/// history reason ≤500). A refused amendment therefore leaves the
/// change tracker exactly as it found it — a later SaveChanges on the
/// same scoped context can never persist half an amendment the caller
/// was told had failed.</summary>
public sealed partial class OrderService
{
    public async Task<OrdersResult<OrderDetailDto>> AmendOrderAsync(
        Guid orderId, AmendOrderRequest request, CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
            return Fail<OrderDetailDto>("orders.validation",
                "A reason is required to correct an order.", 400);
        if (await GuardAsync<OrderDetailDto>(OrdersPermissionNames.Update, fresh: true, ct) is { } guard)
            return guard;
        var order = await LoadTrackedOrNullAsync(orderId, tracking: true, ct);
        if (order is null) return Fail<OrderDetailDto>(NotFoundCode, NotFoundMessage, 404);
        if (!await BranchAllowedAsync(order.BranchId, OrdersPermissionNames.Update, fresh: true, ct))
            return Fail<OrderDetailDto>(ForbiddenCode, ForbiddenMessage, 403);
        if (await GuardTenantActiveAsync<OrderDetailDto>(order.TenantId, ct) is { } suspended)
            return suspended;
        if (request.ExpectedConcurrencyStamp is { } expected && expected != order.ConcurrencyStamp)
            return Fail<OrderDetailDto>("orders.concurrency_conflict",
                "The order was changed by someone else; reload and retry.", 409);
        if (order.OrderStatus is not (OrderStatus.PendingConfirmation
                or OrderStatus.Confirmed or OrderStatus.Preparing))
            return Fail<OrderDetailDto>("orders.invalid_transition",
                "This order can no longer be corrected. Cancel it and place a new order instead.", 409);
        if (order.AmountPaid - order.AmountRefunded > 0)
            return Fail<OrderDetailDto>("orders.refund_required",
                "Money has been collected on this order, so it cannot be corrected. Refund first, then cancel and recreate.", 409);

        // ---- Validate + compose on proposed values; mutate nothing yet.
        // Null field = keep current (the contract); a supplied field
        // must satisfy the same rule placement enforced for it.
        var changes = new List<string>();

        var proposedName = order.CustomerName;
        if (request.CustomerName is not null)
        {
            proposedName = request.CustomerName.Trim();
            if (proposedName.Length == 0 || proposedName.Length > 160)
                return Fail<OrderDetailDto>("orders.validation",
                    "A customer name is required.", 400);
            if (proposedName != order.CustomerName)
                changes.Add($"name {order.CustomerName} -> {proposedName}");
        }

        var proposedPhone = order.CustomerPhone;
        if (request.CustomerPhone is not null)
        {
            // Stored normalized, exactly as placement stores it — a
            // correction must not leave a raw spelling the public
            // status lookup (normalized match) can never find.
            var normalized = OrdersPhone.Normalize(request.CustomerPhone);
            if (normalized is null)
                return Fail<OrderDetailDto>("orders.validation",
                    "A valid Pakistani mobile number is required.", 400);
            proposedPhone = normalized;
            if (proposedPhone != order.CustomerPhone)
                changes.Add($"phone {order.CustomerPhone} -> {proposedPhone}");
        }

        var proposedAddress = order.DeliveryAddress;
        if (request.DeliveryAddress is not null)
        {
            var trimmed = request.DeliveryAddress.Trim();
            if (trimmed.Length > 1000)
                return Fail<OrderDetailDto>("orders.validation",
                    "An order field exceeds its maximum length (delivery fields and notes 1000 characters, line notes 500).", 400);
            if (order.OrderType == OrderType.Delivery && trimmed.Length == 0)
                return Fail<OrderDetailDto>("orders.validation",
                    "A delivery address is required for a delivery order.", 400);
            proposedAddress = trimmed.Length == 0 ? null : trimmed;
            if (proposedAddress != order.DeliveryAddress)
                changes.Add("delivery address changed");
        }

        var proposedInstructions = order.DeliveryInstructions;
        if (request.DeliveryInstructions is not null)
        {
            var trimmed = request.DeliveryInstructions.Trim();
            if (trimmed.Length > 1000)
                return Fail<OrderDetailDto>("orders.validation",
                    "An order field exceeds its maximum length (delivery fields and notes 1000 characters, line notes 500).", 400);
            proposedInstructions = trimmed.Length == 0 ? null : trimmed;
            if (proposedInstructions != order.DeliveryInstructions)
                changes.Add("delivery instructions changed");
        }

        var proposedLines = new List<(OrderItem Item, int Quantity, decimal LineTotal)>();
        var seenItemIds = new HashSet<Guid>();
        foreach (var line in request.Lines ?? Array.Empty<AmendOrderLineRequest>())
        {
            if (line is null)
                return Fail<OrderDetailDto>("orders.validation",
                    "One of the corrected lines is missing.", 400);
            if (!seenItemIds.Add(line.ItemId))
                return Fail<OrderDetailDto>("orders.validation",
                    "The same line was corrected twice. Send each line once.", 400);
            var item = order.Items.FirstOrDefault(i => i.Id == line.ItemId);
            if (item is null)
                return Fail<OrderDetailDto>("orders.validation",
                    "One of the corrected lines is not on this order.", 400);
            if (line.Quantity is < 1 or > 99)
                return Fail<OrderDetailDto>("orders.validation",
                    "Quantity must be between 1 and 99.", 400);
            if (line.Quantity == item.Quantity) continue;
            // Per-unit snapshot price: UnitPrice IS the composed leg
            // (variant replaces base, modifier deltas already added,
            // discount already applied — CatalogResolver's
            // ComposeUnitPrice), and LineTotal was UnitPrice ×
            // quantity at placement. Recomposing from UnitPrice is
            // exact; adding modifier deltas again would double-count.
            var perUnit = item.UnitPrice;
            var lineTotal = Math.Round(perUnit * line.Quantity, 2);
            if (OrdersMoney.Validate(lineTotal, "line total") is { } lineMoneyError)
                return Fail<OrderDetailDto>("orders.validation", lineMoneyError, 400);
            changes.Add($"{item.ProductName} x{item.Quantity} -> x{line.Quantity}");
            proposedLines.Add((item, line.Quantity, lineTotal));
        }
        if (changes.Count == 0)
            return Fail<OrderDetailDto>("orders.validation",
                "Nothing was changed.", 400);

        // Server-side money recalculation from snapshot rates, still on
        // proposed values: unchanged lines keep their frozen totals.
        var proposedByItemId = proposedLines.ToDictionary(p => p.Item.Id, p => p.LineTotal);
        var subtotal = Math.Round(order.Items.Sum(i =>
            proposedByItemId.TryGetValue(i.Id, out var total) ? total : i.LineTotal), 2);
        var discountAmount = order.DiscountType switch
        {
            OrderDiscountType.Percent => Math.Round(subtotal * order.DiscountValue / 100m, 2),
            OrderDiscountType.FixedAmount => Math.Min(order.DiscountValue, subtotal),
            _ => 0m,
        };
        var baseAmount = subtotal - discountAmount;
        var taxAmount = Math.Round(baseAmount * order.TaxRatePercent / 100m, 2);
        var serviceChargeAmount = Math.Round(baseAmount * order.ServiceChargeRatePercent / 100m, 2);
        var newTotal = baseAmount + taxAmount + serviceChargeAmount + order.DeliveryCharge;
        if (OrdersMoney.Validate(subtotal, "subtotal") is { } subtotalError)
            return Fail<OrderDetailDto>("orders.validation", subtotalError, 400);
        if (OrdersMoney.Validate(newTotal, "total") is { } totalError)
            return Fail<OrderDetailDto>("orders.validation", totalError, 400);

        var beforeTotal = order.Total;
        var historyReason = $"{request.Reason.Trim()} | {string.Join("; ", changes)}"
            + $" | total {beforeTotal:0.00} -> {newTotal:0.00}";
        // The history column holds 500: refuse plainly instead of
        // letting the save fail (or truncate the audit) after mutating.
        if (historyReason.Length > 500)
            return Fail<OrderDetailDto>("orders.validation",
                "That correction note is too long. Please write a shorter reason.", 400);

        // ---- Everything validated: apply in one go.
        order.CustomerName = proposedName;
        order.CustomerPhone = proposedPhone;
        order.DeliveryAddress = proposedAddress;
        order.DeliveryInstructions = proposedInstructions;
        foreach (var (item, quantity, lineTotal) in proposedLines)
        {
            item.Quantity = quantity;
            item.LineTotal = lineTotal;
        }
        order.Subtotal = subtotal;
        order.DiscountAmount = discountAmount;
        order.TaxAmount = taxAmount;
        order.ServiceChargeAmount = serviceChargeAmount;
        order.Total = newTotal;
        order.UpdatedAtUtc = UtcNow;
        order.ConcurrencyStamp = Guid.NewGuid();
        _db.OrderStatusHistory.Add(new OrderStatusHistory
        {
            Id = Guid.NewGuid(), OrderId = order.Id, Kind = OrderHistoryKind.Amendment,
            FromStatus = order.OrderStatus, ToStatus = order.OrderStatus,
            ActorUserId = ActorId, ActorKind = OrderActorKind.Staff,
            Reason = historyReason,
            CreatedAtUtc = UtcNow,
        });
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail<OrderDetailDto>("orders.concurrency_conflict",
                "The order was changed by someone else; reload and retry.", 409);
        }
        return OrdersResult<OrderDetailDto>.Success(await LoadDetailAsync(order.Id, ct));
    }
}
