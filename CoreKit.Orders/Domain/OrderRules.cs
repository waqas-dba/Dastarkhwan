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

    /// <summary>The fulfillment value that must be reached before an order of
    /// this type may complete (design §8).</summary>
    public static FulfillmentStatus TerminalFulfillmentFor(OrderType type)
        => type == OrderType.Delivery ? FulfillmentStatus.Delivered : FulfillmentStatus.HandedOver;

    /// <summary>The fulfillment value a fresh order of this type starts at.</summary>
    public static FulfillmentStatus InitialFulfillmentFor(OrderType type)
        => type == OrderType.Delivery ? FulfillmentStatus.AwaitingDispatch : FulfillmentStatus.AwaitingPickup;

    /// <summary>Legal fulfillment moves per current value (design §8); the
    /// service additionally requires the order to be Ready before any move.</summary>
    public static bool IsFulfillmentAdvanceAllowed(FulfillmentStatus from, FulfillmentStatus to) => (from, to) switch
    {
        (FulfillmentStatus.AwaitingPickup, FulfillmentStatus.HandedOver) => true,
        (FulfillmentStatus.AwaitingDispatch, FulfillmentStatus.Dispatched) => true,
        (FulfillmentStatus.AwaitingDispatch, FulfillmentStatus.DeliveryFailed) => true,
        (FulfillmentStatus.Dispatched, FulfillmentStatus.Delivered) => true,
        (FulfillmentStatus.Dispatched, FulfillmentStatus.DeliveryFailed) => true,
        // Dispatch retry (ORD-17 F-3): a failed delivery is not a dead end —
        // the rider goes out again. Ready→Completed still requires Delivered
        // (TerminalFulfillmentFor), so a failed attempt can never complete.
        (FulfillmentStatus.DeliveryFailed, FulfillmentStatus.Dispatched) => true,
        _ => false
    };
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
/// Pakistani mobile normalization for order customer phones: the same accepted
/// spellings and E.164 stored form as Identity's MobileValidator (D-044) —
/// local 03XXXXXXXXX, 923XXXXXXXXX and +923XXXXXXXXX all normalize to +92 plus
/// the ten-digit national number. Orders carries its own copy because module
/// boundaries forbid referencing Identity's implementation; the rule is small,
/// stable and pinned identically in both places.
/// </summary>
public static class OrdersPhone
{
    public static string? Normalize(string? mobile)
    {
        if (string.IsNullOrWhiteSpace(mobile)) return null;
        var trimmed = mobile.Trim();
        if (trimmed.Length > 50) return null;

        var hasPlus = false;
        var digitSeen = false;
        var digits = new System.Text.StringBuilder(trimmed.Length);
        foreach (var c in trimmed)
        {
            if (c >= '0' && c <= '9') { digits.Append(c); digitSeen = true; continue; }
            if (c == '+')
            {
                if (hasPlus || digitSeen) return null;
                hasPlus = true;
                continue;
            }
            if (c is ' ' or '-' or '(' or ')' or '.') continue;
            return null;
        }

        var all = digits.ToString();
        string? national = null;
        if (all.Length == 12 && all.StartsWith("92", StringComparison.Ordinal))
            national = all[2..];
        else if (!hasPlus && all.Length == 11 && all[0] == '0')
            national = all[1..];

        if (national is null || national.Length != 10 || national[0] != '3') return null;
        return "+92" + national;
    }
}
