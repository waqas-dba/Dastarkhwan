using CoreKit.Orders.Contracts;

namespace CoreKit.Orders.Domain;

/// <summary>
/// THE lifecycle table (design §8): the single place legal order-status moves
/// are defined, unit-pinnable and shared by every transition path. Terminal
/// states (Completed / Rejected / Cancelled) have no exits. Fulfillment gating
/// for Completed (terminal-for-type) is enforced by the service on top of this
/// table, because it depends on the order's type, not only its status.
/// </summary>
public static class OrderStatusTransitions
{
    private static readonly IReadOnlyDictionary<OrderStatus, OrderStatus[]> Table =
        new Dictionary<OrderStatus, OrderStatus[]>
        {
            [OrderStatus.PendingConfirmation] = new[]
            {
                OrderStatus.Confirmed, OrderStatus.Rejected, OrderStatus.Cancelled
            },
            [OrderStatus.Confirmed] = new[] { OrderStatus.Preparing, OrderStatus.Cancelled },
            [OrderStatus.Preparing] = new[] { OrderStatus.Ready, OrderStatus.Cancelled },
            // D-115 (N-08): Ready is not a trap — an order that can no
            // longer be handed over (customer gone, delivery permanently
            // failed) must be voidable. Cancel from Ready requires a
            // reason (RequiresReason already demands one for every cancel
            // except from PendingConfirmation), and Completed still
            // requires the terminal-for-type fulfillment, so this exit
            // cannot skip the lifecycle.
            [OrderStatus.Ready] = new[] { OrderStatus.Completed, OrderStatus.Cancelled },
            [OrderStatus.Completed] = Array.Empty<OrderStatus>(),
            [OrderStatus.Rejected] = Array.Empty<OrderStatus>(),
            [OrderStatus.Cancelled] = Array.Empty<OrderStatus>(),
        };

    public static bool IsAllowed(OrderStatus from, OrderStatus to)
        => Table.TryGetValue(from, out var targets) && targets.Contains(to);

    /// <summary>Whether the transition table demands a recorded reason: reject
    /// always; cancel except from PendingConfirmation (the creator/staff early
    /// exit, design §8).</summary>
    public static bool RequiresReason(OrderStatus from, OrderStatus to)
        => to == OrderStatus.Rejected
           || (to == OrderStatus.Cancelled && from != OrderStatus.PendingConfirmation);

    /// <summary>Pickup initial value (also the stored placeholder for
    /// delivery orders, whose fulfilment is Delivery-owned).</summary>
    public static FulfillmentStatus InitialFulfillmentFor(OrderType type)
        => FulfillmentStatus.AwaitingPickup;

    /// <summary>Pickup handover only; the delivery transition table lives
    /// in CoreKit.Delivery.</summary>
    public static bool IsFulfillmentAdvanceAllowed(FulfillmentStatus from, FulfillmentStatus to)
        => from == FulfillmentStatus.AwaitingPickup && to == FulfillmentStatus.HandedOver;
}

/// <summary>
/// THE MONEY STANDARD for Orders (D-100), copied per-module exactly as Catalog
/// and Subscription each carry their own: a money value is valid iff it lies in
/// [0, 9,999,999,999,999,999.99] AND carries at most two decimal places.
/// Violations are rejected, never rounded or truncated.
/// </summary>
public static class OrdersMoney
{
    public const decimal MaxMoney = 9_999_999_999_999_999.99m;

    /// <summary>Returns the error message, or null when the value is valid.</summary>
    public static string? Validate(decimal value, string fieldLabel)
    {
        if (value < 0 || value > MaxMoney)
            return $"The {fieldLabel} must be between zero and the supported maximum.";
        if (decimal.Round(value, 2) != value)
            return $"The {fieldLabel} must have at most two decimal places.";
        return null;
    }

    public static bool IsValid(decimal value) => Validate(value, "amount") is null;
}

/// <summary>
/// Pakistani mobile normalization for order customer phones (D-044).
/// Q-16 (L10-14): delegates to the one shared implementation
/// (CoreKit.Shared.PhoneNumbers) — the same accepted spellings and
/// E.164 stored form Identity and Store use, no longer a private copy.
/// </summary>
public static class OrdersPhone
{
    public static string? Normalize(string? mobile)
        => CoreKit.Shared.PhoneNumbers.Normalize(mobile);
}
