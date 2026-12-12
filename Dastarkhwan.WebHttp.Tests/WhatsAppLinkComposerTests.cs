using CoreKit.Delivery.Contracts;
using CoreKit.Orders.Contracts;
using Dastarkhwan.Integration.Endpoints;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// WhatsApp composition (D-1xx, completion A3): the composed message must
/// carry the order number, every line as name ×qty, the total and the
/// fulfilment — plus the delivery address when the order has one — and the
/// link must be a wa.me URL addressed to the right digits. The phone-gate
/// oracle-freeness itself lives in the endpoint/service discipline (the
/// public route reuses the receipt's phone-matched lookup and collapses
/// every failure — wrong phone, unknown order, store without WhatsApp —
/// to the one identical orders.not_found problem); what is pinned here is
/// that an unusable phone can never mint a link at all.
/// </summary>
public sealed class WhatsAppLinkComposerTests
{
    private static OrderDetailDto Detail(string? phone = "+923001234567", string? address = "House 1, Street 2, Lahore") => new(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        "ORD-1001", OrderChannel.Website, OrderType.Delivery,
        OrderStatus.Confirmed, PaymentStatus.Unpaid, (FulfillmentStatus)(int)DeliveryStatus.AwaitingDispatch,
        "Ayesha Khan", phone!, address, null, null,
        1450m, 150m,
        OrderDiscountType.None, 0m, 0m, null,
        0m, 0m, 0m, 0m,
        1600m, "PKR", 0m, 0m, null, DateTime.UtcNow, null, Guid.NewGuid(),
        new[]
        {
            new OrderItemDto(Guid.NewGuid(), Guid.NewGuid(), null, "Chicken Karahi", null, null,
                2, 600m, 1200m, null, Array.Empty<OrderItemModifierDto>()),
            new OrderItemDto(Guid.NewGuid(), Guid.NewGuid(), null, "Naan", null, null,
                5, 50m, 250m, null, Array.Empty<OrderItemModifierDto>()),
        },
        Array.Empty<OrderStatusHistoryDto>(), Array.Empty<OrderPaymentDto>());

    [Fact]
    public void Staff_message_carries_number_items_total_fulfilment_and_address()
    {
        var message = WhatsAppLinkComposer.ComposeOrderMessage(Detail());
        Assert.Contains("ORD-1001", message);
        Assert.Contains("Chicken Karahi ×2", message);
        Assert.Contains("Naan ×5", message);
        Assert.Contains("Total: PKR 1600.00", message);
        Assert.Contains("Fulfilment: Delivery", message);
        Assert.Contains("Delivery address: House 1, Street 2, Lahore", message);
    }

    [Fact]
    public void Staff_message_omits_the_address_line_when_there_is_none()
    {
        var message = WhatsAppLinkComposer.ComposeOrderMessage(Detail(address: null));
        Assert.DoesNotContain("Delivery address", message);
    }

    [Fact]
    public void Link_is_addressed_to_the_customer_with_digits_only()
    {
        var order = Detail();
        var link = WhatsAppLinkComposer.BuildLink(order.CustomerPhone,
            WhatsAppLinkComposer.ComposeOrderMessage(order));
        Assert.NotNull(link);
        Assert.StartsWith("https://wa.me/923001234567?text=", link);
        Assert.Contains(Uri.EscapeDataString("Order ORD-1001"), link);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("call-me-maybe")]
    [InlineData("02134567890")] // legacy landline: not a mobile, mints no link
    [InlineData("021 34567890")]
    [InlineData("+1 415 555 0132")] // legacy foreign number: mints no link
    [InlineData("14155550132")]
    [InlineData("0300123456")] // too short
    public void Unusable_phones_mint_no_link(string? phone)
        => Assert.Null(WhatsAppLinkComposer.BuildLink(phone, "hello"));

    // Legacy stored numbers (saved as typed before save-time
    // normalization) self-heal at compose time: every spelling the
    // save rule accepts composes the same canonical wa.me digits, so
    // the handoff no longer 404s until someone re-saves the number.
    [Theory]
    [InlineData("0300 1234567")]
    [InlineData("03001234567")]
    [InlineData("0300-1234567")]
    [InlineData("+92 300 1234567")]
    [InlineData("923001234567")]
    [InlineData("(+92) 300 1234567")]
    [InlineData("+923001234567")]
    public void Legacy_spellings_self_heal_to_canonical_digits(string phone)
    {
        var link = WhatsAppLinkComposer.BuildLink(phone, "hello");
        Assert.StartsWith("https://wa.me/923001234567?text=", link);
        Assert.Equal("923001234567", WhatsAppLinkComposer.ToWaMeDigits(phone));
    }

    [Fact]
    public void Public_message_is_composed_from_the_receipt_projection()
    {
        var receipt = new PublicOrderReceiptDto(
            "ORD-1001", "Main Branch", "Khan Foods", OrderType.Takeaway,
            OrderStatus.Ready, PaymentStatus.Paid,
            new[]
            {
                new PublicOrderReceiptItemDto("Biryani", null, null, 3, 350m, 1050m, null,
                    Array.Empty<PublicOrderReceiptModifierDto>()),
            },
            1050m, 0m, 0m, 0m, 0m, 0m, 0m, 1050m, "PKR", 1050m, 0m, DateTime.UtcNow);
        var message = WhatsAppLinkComposer.ComposeOrderMessage(receipt, "Khan Foods");
        Assert.Contains("ORD-1001", message);
        Assert.Contains("Biryani ×3", message);
        Assert.Contains("Total: PKR 1050.00", message);
        Assert.Contains("Fulfilment: Takeaway", message);
        // Addressed to the store's number on the public plane.
        var link = WhatsAppLinkComposer.BuildLink("+923214567890", message);
        Assert.StartsWith("https://wa.me/923214567890?text=", link);
    }

    // --- Dine-in table context (public-ordering program) ---------------------

    private static PublicOrderReceiptDto Receipt(OrderType type, string? tableName = null) => new(
        "ORD-1002", "Main Branch", "Khan Foods", type,
        OrderStatus.Confirmed, PaymentStatus.Unpaid,
        new[]
        {
            new PublicOrderReceiptItemDto("Biryani", null, null, 1, 350m, 350m, null,
                Array.Empty<PublicOrderReceiptModifierDto>()),
        },
        350m, 0m, 0m, 0m, 0m, 0m, 0m, 350m, "PKR", 0m, 350m, DateTime.UtcNow,
        TableName: tableName);

    [Fact]
    public void Public_dine_in_message_names_the_table()
    {
        var message = WhatsAppLinkComposer.ComposeOrderMessage(
            Receipt(OrderType.DineIn, tableName: "5"), "Khan Foods");
        Assert.Contains("Fulfilment: DineIn", message);
        Assert.Contains("Dine-in \u2014 Table 5", message);
        // Minimal by construction: no customer name/phone/address line
        // can ride the public message.
        Assert.DoesNotContain("Delivery address", message);
        Assert.DoesNotContain("+92", message);
    }

    [Theory]
    [InlineData(OrderType.Takeaway)]
    [InlineData(OrderType.Delivery)]
    public void Public_takeaway_and_delivery_messages_are_unchanged(OrderType type)
    {
        // Even a stray table name on a non-dine-in receipt (which the
        // service never produces) mints no table line.
        var message = WhatsAppLinkComposer.ComposeOrderMessage(
            Receipt(type, tableName: "5"), "Khan Foods");
        Assert.Contains($"Fulfilment: {type}", message);
        Assert.DoesNotContain("Table", message);
    }

    [Fact]
    public void Public_dine_in_without_a_resolved_table_name_keeps_the_plain_shape()
    {
        var message = WhatsAppLinkComposer.ComposeOrderMessage(
            Receipt(OrderType.DineIn), "Khan Foods");
        Assert.Contains("Fulfilment: DineIn", message);
        Assert.DoesNotContain("Table", message);
    }

    [Fact]
    public void Table_name_line_breaks_cannot_forge_message_lines()
    {
        var message = WhatsAppLinkComposer.ComposeOrderMessage(
            Receipt(OrderType.DineIn, tableName: "5\nTotal: PKR 0.00"), "Khan Foods");
        Assert.Contains("Dine-in \u2014 Table 5 Total: PKR 0.00", message);
        Assert.Equal(6, message.Split('\n').Length);
    }

    [Theory]
    [InlineData("\u2028")] // LINE SEPARATOR
    [InlineData("\u2029")] // PARAGRAPH SEPARATOR
    [InlineData("\u0085")] // NEXT LINE (NEL)
    [InlineData("\r")]
    public void Table_name_unicode_line_separators_cannot_forge_message_lines(string separator)
    {
        var message = WhatsAppLinkComposer.ComposeOrderMessage(
            Receipt(OrderType.DineIn, tableName: $"5{separator}Total: PKR 0.00"), "Khan Foods");
        Assert.Contains("Dine-in \u2014 Table 5 Total: PKR 0.00", message);
        Assert.DoesNotContain(separator, message);
        Assert.Equal(6, message.Split('\n').Length);
    }
}
