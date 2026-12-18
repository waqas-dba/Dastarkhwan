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
            new OrderItemDto(Guid.NewGuid(), Guid.NewGuid(), null, "Chicken Karahi", null,
                2, 600m, 1200m, null, Array.Empty<OrderItemModifierDto>()),
            new OrderItemDto(Guid.NewGuid(), Guid.NewGuid(), null, "Naan", null,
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
        Assert.Contains("Type: Delivery", message);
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
                new PublicOrderReceiptItemDto("Biryani", null, 3, 350m, 1050m, null, Array.Empty<PublicOrderReceiptModifierDto>()),
            },
            1050m, 0m, 0m, 0m, 0m, 0m, 0m, 1050m, "PKR", 1050m, 0m, DateTime.UtcNow);
        var message = WhatsAppLinkComposer.ComposeOrderMessage(receipt, "Khan Foods");
        Assert.Contains("ORD-1001", message);
        Assert.Contains("Biryani ×3", message);
        Assert.Contains("Total: PKR 1050.00", message);
        Assert.Contains("Type: Takeaway", message);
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
            new PublicOrderReceiptItemDto("Biryani", null, 1, 350m, 350m, null, Array.Empty<PublicOrderReceiptModifierDto>()),
        },
        350m, 0m, 0m, 0m, 0m, 0m, 0m, 350m, "PKR", 0m, 350m, DateTime.UtcNow,
        TableName: tableName);

    [Fact]
    public void Public_dine_in_message_names_the_table()
    {
        var message = WhatsAppLinkComposer.ComposeOrderMessage(
            Receipt(OrderType.DineIn, tableName: "5"), "Khan Foods");
        Assert.Contains("Type: Dine-in", message);
        Assert.Contains("Dine-in \u2014 Table 5", message);
        // No delivery address on a dine-in order; the customer's phone
        // number itself never rides the message (WhatsApp shows sender).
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
        Assert.Contains(type == OrderType.Takeaway ? "Type: Takeaway" : "Type: Delivery", message);
        Assert.DoesNotContain("Table", message);
    }

    [Fact]
    public void Public_dine_in_without_a_resolved_table_name_keeps_the_plain_shape()
    {
        var message = WhatsAppLinkComposer.ComposeOrderMessage(
            Receipt(OrderType.DineIn), "Khan Foods");
        Assert.Contains("Type: Dine-in", message);
        Assert.DoesNotContain("Table", message);
    }

    [Fact]
    public void Table_name_line_breaks_cannot_forge_message_lines()
    {
        var message = WhatsAppLinkComposer.ComposeOrderMessage(
            Receipt(OrderType.DineIn, tableName: "5\nTotal: PKR 0.00"), "Khan Foods");
        Assert.Contains("Dine-in \u2014 Table 5 Total: PKR 0.00", message);
        Assert.Equal(9, message.Split('\n').Length);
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
        Assert.Equal(9, message.Split('\n').Length);
    }

    [Fact]
    public void Public_delivery_message_is_fulfillable_from_whatsapp_alone()
    {
        var receipt = new PublicOrderReceiptDto(
            "DK-MAIN-20261213-0007", "Main Branch", "Khan Foods", OrderType.Delivery,
            OrderStatus.PendingConfirmation, PaymentStatus.Unpaid,
            new[]
            {
                new PublicOrderReceiptItemDto("Chicken Burger", "Large", 2, 790m, 1580m,
                    "Less spicy", new[]
                    {
                        new PublicOrderReceiptModifierDto("Extra Cheese", 80m),
                        new PublicOrderReceiptModifierDto("Cola", 60m),
                    }),
            },
            1580m, 0m, 0m, 0m, 0m, 0m, 150m, 1730m, "PKR", 0m, 1730m, DateTime.UtcNow,
            PaymentIntent: OrderPaymentIntent.CashOnDelivery,
            CustomerName: "Ayesha Khan",
            DeliveryAddress: "House 1, Street 2, Lahore",
            DeliveryInstructions: "Ring the bell",
            Notes: "Call on arrival");
        var message = WhatsAppLinkComposer.ComposeOrderMessage(receipt, "Khan Foods");
        Assert.Contains("Order placed: DK-MAIN-20261213-0007", message);
        Assert.Contains("saved in the shop system", message);
        Assert.Contains("Branch: Main Branch", message);
        Assert.Contains("Customer: Ayesha Khan", message);
        Assert.Contains("Chicken Burger (Large) ×2 — PKR 1580.00", message);
        Assert.Contains("Extra Cheese (+PKR 80.00 \u00d72 = PKR 160.00)", message);
        Assert.Contains("Cola (+PKR 60.00 \u00d72 = PKR 120.00)", message);
        Assert.Contains("Note: Less spicy", message);
        Assert.Contains("Order note: Call on arrival", message);
        Assert.Contains("Type: Delivery", message);
        Assert.Contains("Delivery address: House 1, Street 2, Lahore", message);
        Assert.Contains("Delivery instructions: Ring the bell", message);
        Assert.Contains("Delivery charge: PKR 150.00", message);
        Assert.Contains("Total: PKR 1730.00", message);
        Assert.Contains("Pay cash on delivery: PKR 1730.00", message);
        Assert.Contains("waiting for the shop to confirm", message);
        Assert.DoesNotContain("PendingConfirmation", message);
    }

    [Fact]
    public void Q03_deal_components_savings_and_discount_was_price_ride_both_messages()
    {
        // Public plane: deal line with composition + per-unit saving
        // (line saving multiplies), discounted line with was-price.
        var receipt = new PublicOrderReceiptDto(
            "ORD-2001", "Main Branch", "Khan Foods", OrderType.Takeaway,
            OrderStatus.Confirmed, PaymentStatus.Unpaid,
            new[]
            {
                new PublicOrderReceiptItemDto("Family Deal", null, 2, 810m, 1620m, null,
                    Array.Empty<PublicOrderReceiptModifierDto>(),
                    IsDeal: true,
                    Components: new[]
                    {
                        new PublicOrderReceiptDealComponentDto("Chicken Burger", 2),
                        new PublicOrderReceiptDealComponentDto("Fries", 1),
                    },
                    OriginalUnitPrice: 900m,
                    DiscountType: ProductDiscountType.Percentage, DiscountValue: 10m,
                    SavingsAmount: 490m),
                new PublicOrderReceiptItemDto("Karahi", null, 1, 800m, 800m, null,
                    Array.Empty<PublicOrderReceiptModifierDto>(),
                    OriginalUnitPrice: 1000m,
                    DiscountType: ProductDiscountType.Percentage, DiscountValue: 20m),
            },
            2420m, 0m, 0m, 0m, 0m, 0m, 0m, 2420m, "PKR", 0m, 2420m, DateTime.UtcNow);
        var message = WhatsAppLinkComposer.ComposeOrderMessage(receipt, "Khan Foods");
        Assert.Contains("In this deal: Chicken Burger x2, Fries x1", message);
        Assert.Contains("Save PKR 980.00", message); // 490 x 2 deals
        Assert.Contains("Was PKR 1000.00", message);
        // The deal's was-price is subsumed by the saving — one claim.
        Assert.DoesNotContain("Was PKR 1800.00", message);

        // Staff plane: same composition from the staff DTO.
        var detail = Detail() with
        {
            Items = new[]
            {
                new OrderItemDto(Guid.NewGuid(), Guid.NewGuid(), null, "Family Deal", null,
                    1, 810m, 810m, null, Array.Empty<OrderItemModifierDto>(),
                    IsDeal: true,
                    DealComponents: new[]
                    {
                        new OrderItemDealComponentDto("Chicken Burger", 2),
                    },
                    OriginalUnitPrice: 900m, SavingsAmount: 490m),
            },
        };
        var staff = WhatsAppLinkComposer.ComposeOrderMessage(detail);
        Assert.Contains("In this deal: Chicken Burger x2", staff);
        Assert.Contains("Save PKR 490.00", staff);
    }
}
