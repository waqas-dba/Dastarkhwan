using System.Reflection;
using CoreKit.Printing.Contracts;
using Xunit;

namespace CoreKit.Printing.Tests;

/// <summary>
/// Print document composition (D-173): the split is structural — the
/// kitchen DTO has no field for phone/address/money, the customer
/// DTO none for prep notes or the discount reason (reflection pins,
/// so a future field addition fails here first). Branch policy gates
/// the print action, never the document read: a disabled branch
/// still serves both documents, carrying the disabled flags.
/// </summary>
public sealed class PrintingDocumentTests
{
    [Fact]
    public async Task Receipt_document_carries_snapshot_money_identity_and_policy()
    {
        using var h = new PrintingHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateBranchPrintSettingsRequest(true, true, false, "Shukriya"));

        var result = await h.Service.GetReceiptDocumentAsync(order.OrderId);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var doc = result.Value!;
        Assert.Equal(order.OrderNumber, doc.OrderNumber);
        Assert.Equal("Dastarkhwan Test", doc.StoreName);
        Assert.Equal("Main Branch", doc.BranchName);
        Assert.Equal("https://cdn.example/logo.png", doc.StoreLogoUrl);
        Assert.Equal("0300-2222222", doc.BranchPhone);
        Assert.Equal("Main Bazaar, Mirpur", doc.BranchAddress);
        Assert.Equal("Asia/Karachi", doc.BranchTimezone);
        Assert.Equal("Delivery", doc.OrderType);
        Assert.Equal("Ayesha Khan", doc.CustomerName);
        Assert.Equal("+923001234567", doc.CustomerPhone);
        Assert.Equal(4455m, doc.Total);
        Assert.Equal(200m, doc.DiscountAmount);
        Assert.Equal(4455m, doc.OutstandingAmount);
        Assert.False(doc.Settings.ShowLogoOnReceipt);
        Assert.Equal("Shukriya", doc.Settings.ReceiptFooterText);

        var karahi = doc.Items[0];
        Assert.Equal("Chicken Karahi", karahi.ProductName);
        Assert.Equal(1800m, karahi.LineTotal);
        Assert.Equal("Extra cheese", karahi.Modifiers.Single().Name);
        Assert.Equal(100m, karahi.Modifiers.Single().PriceDelta);
        var deal = doc.Items[1];
        Assert.True(deal.IsDeal);
        Assert.Equal(2, deal.DealComponents.Count);
        Assert.Equal(300m, deal.SavingsAmount);
    }

    [Fact]
    public async Task Kitchen_document_carries_prep_notes_and_no_money_or_contact()
    {
        using var h = new PrintingHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);

        var result = await h.Service.GetKitchenDocumentAsync(order.OrderId);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        var doc = result.Value!;
        Assert.Equal("Ayesha Khan", doc.CustomerName);
        Assert.Equal("Main Branch", doc.BranchName);
        Assert.True(doc.KitchenPrintingEnabled);
        var karahi = doc.Items[0];
        Assert.Equal("Extra ginger, no green chilli", karahi.PrepNotes);
        Assert.Equal("Medium spicy", karahi.Notes);
        Assert.Equal("Extra cheese", karahi.Modifiers.Single().Name);
        Assert.True(doc.Items[1].IsDeal);
        Assert.Equal("Naan", doc.Items[1].DealComponents[1].Name);
    }

    [Fact]
    public async Task Disabled_policy_still_serves_both_documents_with_flags_off()
    {
        using var h = new PrintingHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateBranchPrintSettingsRequest(false, false, true));

        var receipt = await h.Service.GetReceiptDocumentAsync(order.OrderId);
        Assert.True(receipt.IsSuccess, receipt.Failure?.Code);
        Assert.False(receipt.Value!.Settings.ReceiptPrintingEnabled);

        var kitchen = await h.Service.GetKitchenDocumentAsync(order.OrderId);
        Assert.True(kitchen.IsSuccess, kitchen.Failure?.Code);
        Assert.False(kitchen.Value!.KitchenPrintingEnabled);
    }

    [Fact]
    public async Task Document_reads_never_audit_and_never_mutate()
    {
        using var h = new PrintingHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        await h.Service.GetReceiptDocumentAsync(order.OrderId);
        await h.Service.GetKitchenDocumentAsync(order.OrderId);
        Assert.Equal(0, h.Db.AuditLogs.Count());
        Assert.Equal(0, h.Db.BranchSettings.Count());
    }

    [Fact]
    public void Kitchen_dto_structurally_has_no_phone_address_or_money()
    {
        var forbidden = new[]
        {
            "Phone", "Address", "Instructions", "Price", "Total", "Amount",
            "Discount", "Tax", "Charge", "Currency", "Payment", "Savings",
            "Subtotal", "Outstanding", "Paid", "Refunded",
        };
        foreach (var type in new[]
                 {
                     typeof(KitchenPrintDocumentDto), typeof(KitchenPrintItemDto),
                     typeof(KitchenPrintModifierDto),
                 })
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.DoesNotContain(forbidden,
                    word => property.Name.Contains(word, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public void Customer_dto_structurally_has_no_prep_notes_or_discount_reason()
    {
        foreach (var type in new[]
                 {
                     typeof(ReceiptPrintDocumentDto), typeof(ReceiptPrintItemDto),
                     typeof(ReceiptPrintModifierDto),
                 })
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.DoesNotContain("PrepNotes", property.Name, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("DiscountReason", property.Name, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Reason", property.Name, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
