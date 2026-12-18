using System.Globalization;
using CoreKit.Orders.Contracts;
using CoreKit.Store.Contracts;

namespace Dastarkhwan.Integration.Endpoints;

/// <summary>
/// WhatsApp order-message composition (D-1xx, completion program A3): the
/// server composes a readable order message and returns a wa.me
/// click-to-chat URL — the D-044 MANUAL-share pattern throughout. A person
/// (staff member or customer) opens the link and presses send in WhatsApp
/// themselves; nothing is ever sent automatically, and there is no WhatsApp
/// Business API integration. Pure and static so the composition is
/// unit-testable without a host or a database.
///
/// Two directions, two recipients:
///  • staff → customer: addressed to the CUSTOMER's phone (from the order),
///    composed from the staff order detail;
///  • customer → store: addressed to the STORE's WhatsApp number (the
///    branch's resolved number — branch override, store fallback, per the
///    D-048 contact model — as projected on Store's public profile),
///    composed from the customer's own phone-gated public receipt.
/// </summary>
public static class WhatsAppLinkComposer
{
    /// <summary>
    /// Normalizes a phone to wa.me digits (international form, no '+', no
    /// separators), or null when the value is not a Pakistani mobile in
    /// any accepted spelling. The normalization is Store's own rule
    /// (<see cref="StoreWhatsAppNumber.Normalize"/>, shared via
    /// Store.Contracts): newly saved numbers are already canonical
    /// +92…, but a legacy row stored as typed ("0300 1234567",
    /// "03001234567") self-heals here instead of answering the
    /// oracle-free 404 until someone re-saves it. A legacy landline or
    /// foreign number still mints no link — it is not a WhatsApp
    /// recipient this product can address, exactly as before. Both
    /// directions (staff → customer, customer → store) share this one
    /// rule through <see cref="BuildLink"/>.
    /// </summary>
    public static string? ToWaMeDigits(string? phone)
        => StoreWhatsAppNumber.Normalize(phone)?[1..];

    /// <summary>Builds the wa.me URL for a recipient phone + message, or null when the phone is unusable.</summary>
    public static string? BuildLink(string? recipientPhone, string message)
    {
        var digits = ToWaMeDigits(recipientPhone);
        return digits is null ? null : $"https://wa.me/{digits}?text={Uri.EscapeDataString(message)}";
    }

    /// <summary>
    /// The staff-plane message from the full order detail (Phase 2, L4 F-3
    /// completeness): order reference, customer, every line with variant,
    /// modifiers, quantity, line note and line total, order note, type,
    /// delivery address + instructions, total and the cash still to pay.
    /// A reader must be able to fulfil/verify the order from this message
    /// alone; the portal remains the system of record.
    /// </summary>
    public static string ComposeOrderMessage(OrderDetailDto order)
    {
        var lines = new List<string>
        {
            $"Order {order.OrderNumber}",
            $"Customer: {Clean(order.CustomerName)} ({Clean(order.CustomerPhone)})",
        };
        foreach (var item in order.Items)
        {
            lines.Add(LineText(item.ProductName, item.VariantName, item.Quantity,
                item.Modifiers.Select(m => (m.ModifierName, m.PriceDelta)),
                item.Notes, order.Currency, item.LineTotal,
                // Q-03: deal composition + price history as sold.
                item.IsDeal
                    ? (item.DealComponents ?? Array.Empty<OrderItemDealComponentDto>())
                        .Select(c => (c.ComponentName, c.Quantity))
                    : null,
                item.OriginalUnitPrice, item.UnitPrice, item.SavingsAmount));
        }
        if (!string.IsNullOrWhiteSpace(order.Notes))
            lines.Add($"Order note: {Clean(order.Notes)}");
        lines.Add($"Type: {TypeText(order.OrderType)}");
        if (!string.IsNullOrWhiteSpace(order.DeliveryAddress))
            lines.Add($"Delivery address: {Clean(order.DeliveryAddress)}");
        if (!string.IsNullOrWhiteSpace(order.DeliveryInstructions))
            lines.Add($"Delivery instructions: {Clean(order.DeliveryInstructions)}");
        lines.Add($"Total: {Money(order.Currency, order.Total)}");
        lines.Add(PaymentText(order.OrderType, order.PaymentIntent, order.Currency,
            order.Total - (order.AmountPaid - order.AmountRefunded)));
        lines.Add($"Status: {StatusText(order.Status)}");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// The public-plane message from the customer's own phone-gated receipt
    /// (Phase 2, L4 F-3): the same completeness as the staff message —
    /// variant, modifiers, quantities, line notes/totals, branch, type,
    /// delivery address + instructions, order note, customer name, total
    /// and the cash-on-delivery / cash-at-counter amount still to pay — so
    /// the shop can fulfil from WhatsApp alone if it works that way. The
    /// header states the order is already placed/saved in the shop system:
    /// this message is the customer pressing Send in WhatsApp, never a
    /// claim that WhatsApp placed or sent anything by itself, and the
    /// order exists in the portal whether or not the message is sent.
    /// Every customer/staff-entered text is line-break-collapsed so it
    /// cannot forge extra message lines.
    /// </summary>
    public static string ComposeOrderMessage(PublicOrderReceiptDto receipt, string storeName)
    {
        var lines = new List<string>
        {
            $"Order placed: {receipt.OrderNumber} — {Clean(storeName)}",
            "This order is saved in the shop system. I am sending it on WhatsApp also.",
        };
        if (!string.IsNullOrWhiteSpace(receipt.BranchName))
            lines.Add($"Branch: {Clean(receipt.BranchName)}");
        if (!string.IsNullOrWhiteSpace(receipt.CustomerName))
            lines.Add($"Customer: {Clean(receipt.CustomerName)}");
        foreach (var item in receipt.Items)
        {
            lines.Add(LineText(item.ProductName, item.VariantName, item.Quantity,
                item.Modifiers.Select(m => (m.ModifierName, m.PriceDelta)),
                item.Notes, receipt.Currency, item.LineTotal,
                item.IsDeal
                    ? (item.Components ?? Array.Empty<PublicOrderReceiptDealComponentDto>())
                        .Select(c => (c.Name, c.Quantity))
                    : null,
                item.OriginalUnitPrice, item.UnitPrice, item.SavingsAmount));
        }
        if (!string.IsNullOrWhiteSpace(receipt.Notes))
            lines.Add($"Order note: {Clean(receipt.Notes)}");
        lines.Add($"Type: {TypeText(receipt.OrderType)}");
        if (receipt.OrderType == OrderType.DineIn
            && !string.IsNullOrWhiteSpace(receipt.TableName))
            lines.Add($"Dine-in — Table {Clean(receipt.TableName)}");
        if (!string.IsNullOrWhiteSpace(receipt.DeliveryAddress))
            lines.Add($"Delivery address: {Clean(receipt.DeliveryAddress)}");
        if (!string.IsNullOrWhiteSpace(receipt.DeliveryInstructions))
            lines.Add($"Delivery instructions: {Clean(receipt.DeliveryInstructions)}");
        if (receipt.DeliveryCharge > 0)
            lines.Add($"Delivery charge: {Money(receipt.Currency, receipt.DeliveryCharge)}");
        lines.Add($"Total: {Money(receipt.Currency, receipt.Total)}");
        lines.Add(PaymentText(receipt.OrderType, receipt.PaymentIntent,
            receipt.Currency, receipt.OutstandingAmount));
        lines.Add($"Status: {StatusText(receipt.Status)}");
        return string.Join("\n", lines);
    }

    private static string LineText(string productName, string? variantName, int quantity,
        IEnumerable<(string Name, decimal PriceDelta)> modifiers, string? notes,
        string currency, decimal lineTotal,
        IEnumerable<(string Name, int Quantity)>? dealComponents = null,
        decimal? originalUnitPrice = null, decimal unitPrice = 0m,
        decimal? savingsPerUnit = null)
    {
        var text = $"{Clean(productName)}";
        if (!string.IsNullOrWhiteSpace(variantName))
            text += $" ({Clean(variantName)})";
        text += $" ×{quantity} — {Money(currency, lineTotal)}";
        // Modifier deltas are per unit; with quantity > 1 say so, or the
        // message implies a smaller extra charge than the line total has.
        var mods = modifiers
            .Select(m => m.PriceDelta > 0
                ? quantity > 1
                    ? $"{Clean(m.Name)} (+{Money(currency, m.PriceDelta)} ×{quantity} = {Money(currency, m.PriceDelta * quantity)})"
                    : $"{Clean(m.Name)} (+{Money(currency, m.PriceDelta)})"
                : Clean(m.Name))
            .ToArray();
        if (mods.Length > 0)
            text += $"\n  + {string.Join(", ", mods)}";
        // Q-03: what is inside the deal (per deal, as sold), the
        // genuine saving, and a discounted line's was-price — all
        // from placement snapshots, never recomputed. Savings are
        // per unit on the snapshot, so the line saving multiplies.
        var components = dealComponents?.ToArray() ?? Array.Empty<(string, int)>();
        if (components.Length > 0)
            text += $"\n  In this deal: {string.Join(", ", components.Select(c => $"{Clean(c.Name)} x{c.Quantity}"))}";
        if (savingsPerUnit is { } saving && saving > 0)
            text += $"\n  Save {Money(currency, saving * quantity)}";
        else if (originalUnitPrice is { } original && original > unitPrice)
            text += $"\n  Was {Money(currency, original * quantity)}";
        if (!string.IsNullOrWhiteSpace(notes))
            text += $"\n  Note: {Clean(notes)}";
        return text;
    }

    private static string Money(string currency, decimal amount)
        => $"{currency} {amount.ToString("0.00", CultureInfo.InvariantCulture)}";

    /// <summary>Cash truth (COD-only product): what is still to pay and how.
    /// Never claims paid when money is outstanding; a zero/settled balance
    /// says so plainly.</summary>
    private static string PaymentText(OrderType type, OrderPaymentIntent? intent,
        string currency, decimal outstanding)
    {
        if (outstanding <= 0)
            return "Payment: Paid";
        return type == OrderType.Delivery || intent == OrderPaymentIntent.CashOnDelivery
            ? $"Pay cash on delivery: {Money(currency, outstanding)}"
            : $"Pay cash at counter: {Money(currency, outstanding)}";
    }

    private static string TypeText(OrderType type) => type switch
    {
        OrderType.Delivery => "Delivery",
        OrderType.Takeaway => "Takeaway",
        OrderType.DineIn => "Dine-in",
        OrderType.WalkIn => "Walk-in",
        _ => type.ToString(),
    };

    /// <summary>Plain words, never the raw enum (low-literacy readers).</summary>
    private static string StatusText(OrderStatus status) => status switch
    {
        OrderStatus.PendingConfirmation => "Placed — waiting for the shop to confirm",
        OrderStatus.Confirmed => "Confirmed by the shop",
        OrderStatus.Preparing => "Being prepared",
        OrderStatus.Ready => "Ready",
        OrderStatus.Completed => "Completed",
        OrderStatus.Cancelled => "Cancelled",
        OrderStatus.Rejected => "Rejected by the shop",
        _ => status.ToString(),
    };

    private static string Clean(string? text)
        => string.IsNullOrWhiteSpace(text) ? string.Empty : CollapseLineBreaks(text);

    private static string CollapseLineBreaks(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (chars[i] is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029')
                chars[i] = ' ';
        return new string(chars).Trim();
    }
}
