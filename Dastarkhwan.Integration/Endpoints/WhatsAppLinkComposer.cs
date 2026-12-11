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
    /// The staff-plane message from the full order detail: order number,
    /// each line as "name ×qty", the total, the fulfilment (order type) and
    /// the delivery address when the order carries one.
    /// </summary>
    public static string ComposeOrderMessage(OrderDetailDto order)
    {
        var lines = new List<string> { $"Order {order.OrderNumber}" };
        foreach (var item in order.Items)
            lines.Add($"{item.ProductName} ×{item.Quantity}");
        lines.Add($"Total: {order.Currency} {order.Total.ToString("0.00", CultureInfo.InvariantCulture)}");
        lines.Add($"Fulfilment: {order.OrderType}");
        if (!string.IsNullOrWhiteSpace(order.DeliveryAddress))
            lines.Add($"Delivery address: {order.DeliveryAddress}");
        lines.Add($"Status: {order.Status}");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// The public-plane message from the customer's own receipt projection
    /// (the id-free public DTO): the same readable shape. The public
    /// projection deliberately carries no delivery address, so that line is
    /// absent here — the customer composing this message knows their own
    /// address, and the store sees it on the order itself. A dine-in
    /// order additionally names its table (public-ordering program):
    /// the receipt's TableName is resolved server-side from the order's
    /// own table association, never supplied by the customer, so the
    /// shop can match the message to the table at a glance. The
    /// message stays minimal — no customer name, phone, address or
    /// coordinates ever join it.
    /// </summary>
    public static string ComposeOrderMessage(PublicOrderReceiptDto receipt, string storeName)
    {
        var lines = new List<string> { $"Order {receipt.OrderNumber} — {storeName}" };
        foreach (var item in receipt.Items)
            lines.Add($"{item.ProductName} ×{item.Quantity}");
        lines.Add($"Total: {receipt.Currency} {receipt.Total.ToString("0.00", CultureInfo.InvariantCulture)}");
        lines.Add($"Fulfilment: {receipt.OrderType}");
        if (receipt.OrderType == OrderType.DineIn
            && !string.IsNullOrWhiteSpace(receipt.TableName))
            // The table name is staff-entered display text: collapse
            // any line breaks — CR/LF plus the Unicode line/paragraph
            // separators (U+2028/U+2029) and NEL (U+0085), which some
            // renderers also break lines on — so it can never forge
            // extra message lines in the composed text.
            lines.Add($"Dine-in — Table {CollapseLineBreaks(receipt.TableName)}");
        lines.Add($"Status: {receipt.Status}");
        return string.Join("\n", lines);
    }

    private static string CollapseLineBreaks(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (chars[i] is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029')
                chars[i] = ' ';
        return new string(chars).Trim();
    }
}
