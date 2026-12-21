using CoreKit.FeatureFlags.Contracts;
using CoreKit.Printing.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Printing.Tests;

/// <summary>The printing.enabled feature-flag gate (first flag
/// consumer, owner 2026-12-20): document generation and settings
/// WRITE are gated server-side after the permission legs; settings
/// READ stays available while the flag is off. Test print has no
/// server leg (local browser action) and is not gated here.</summary>
public sealed class PrintingFeatureFlagGateTests
{
    private static UpdateBranchPrintSettingsRequest Change() => new(
        ReceiptPrintingEnabled: true, KitchenPrintingEnabled: false,
        ShowLogoOnReceipt: true, ReceiptFooterText: "Visit again soon!");

    [Fact]
    public async Task Flag_off_refuses_documents_and_settings_write_but_settings_read_stays()
    {
        using var h = new PrintingHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        h.FeatureFlags.Enabled = false;

        var receipt = await h.Service.GetReceiptDocumentAsync(order.OrderId);
        Assert.False(receipt.IsSuccess);
        Assert.Equal(403, receipt.Failure!.HttpStatus);
        Assert.Equal("printing.feature_disabled", receipt.Failure.Code);
        Assert.Contains("turned off", receipt.Failure.Message);

        var kitchen = await h.Service.GetKitchenDocumentAsync(order.OrderId);
        Assert.False(kitchen.IsSuccess);
        Assert.Equal(403, kitchen.Failure!.HttpStatus);
        Assert.Equal("printing.feature_disabled", kitchen.Failure.Code);

        var write = await h.Service.UpdateSettingsAsync(h.BranchId, Change());
        Assert.False(write.IsSuccess);
        Assert.Equal(403, write.Failure!.HttpStatus);
        Assert.Equal("printing.feature_disabled", write.Failure.Code);
        // Nothing was written or audited by the refused change.
        Assert.Empty(await h.Db.BranchSettings.ToListAsync());
        Assert.Empty(await h.Db.AuditLogs.ToListAsync());

        // Settings read is never gated: the real saved policy (here
        // the defaults) stays visible while printing is off.
        var read = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.True(read.IsSuccess, read.Failure?.Message);
        Assert.True(read.Value!.ReceiptPrintingEnabled);
    }

    [Fact]
    public async Task Flag_on_allows_documents_and_write_and_asks_about_the_resolved_tenant()
    {
        using var h = new PrintingHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);

        Assert.True((await h.Service.GetReceiptDocumentAsync(order.OrderId)).IsSuccess);
        Assert.True((await h.Service.GetKitchenDocumentAsync(order.OrderId)).IsSuccess);
        Assert.True((await h.Service.UpdateSettingsAsync(h.BranchId, Change())).IsSuccess);

        // Every gated operation evaluated printing.enabled for the
        // resolved tenant from context — never a client-supplied id.
        Assert.Equal(3, h.FeatureFlags.Evaluations.Count);
        Assert.All(h.FeatureFlags.Evaluations, evaluation =>
        {
            Assert.Equal(KnownFeatureFlags.PrintingEnabled, evaluation.Key);
            Assert.Equal(h.TenantId, evaluation.TenantId);
        });
    }

    [Fact]
    public async Task Permission_is_still_required_whether_the_flag_is_on_or_off()
    {
        using var h = new PrintingHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        h.OnlyTenantPermissions();

        h.FeatureFlags.Enabled = true;
        var receiptOn = await h.Service.GetReceiptDocumentAsync(order.OrderId);
        Assert.Equal("printing.forbidden", receiptOn.Failure!.Code);
        var writeOn = await h.Service.UpdateSettingsAsync(h.BranchId, Change());
        Assert.Equal("printing.forbidden", writeOn.Failure!.Code);

        // Flag off does not mask the permission refusal, and the
        // flag is not even consulted for an unauthorized caller.
        h.FeatureFlags.Enabled = false;
        h.FeatureFlags.Evaluations.Clear();
        var receiptOff = await h.Service.GetReceiptDocumentAsync(order.OrderId);
        Assert.Equal(403, receiptOff.Failure!.HttpStatus);
        Assert.Equal("printing.forbidden", receiptOff.Failure.Code);
        Assert.Empty(h.FeatureFlags.Evaluations);
    }

    [Fact]
    public async Task Unwired_or_throwing_evaluator_fails_closed_but_read_stays()
    {
        using var h = new PrintingHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);

        var unwired = h.ServiceWithEvaluator(null);
        var receipt = await unwired.GetReceiptDocumentAsync(order.OrderId);
        Assert.Equal("printing.feature_disabled", receipt.Failure!.Code);
        Assert.True((await unwired.GetSettingsAsync(h.BranchId)).IsSuccess);

        h.FeatureFlags.Throw = true;
        var kitchen = await h.Service.GetKitchenDocumentAsync(order.OrderId);
        Assert.Equal("printing.feature_disabled", kitchen.Failure!.Code);
        var write = await h.Service.UpdateSettingsAsync(h.BranchId, Change());
        Assert.Equal("printing.feature_disabled", write.Failure!.Code);
        Assert.True((await h.Service.GetSettingsAsync(h.BranchId)).IsSuccess);
        Assert.Empty(await h.Db.BranchSettings.ToListAsync());
    }

    [Fact]
    public async Task Gate_is_per_tenant_one_business_off_does_not_block_another()
    {
        using var h = new PrintingHarness();
        var otherTenantId = Guid.NewGuid();
        h.Branches.Add(otherTenantId, h.BranchId);
        var ownOrder = h.Orders.Add(h.TenantId, h.BranchId);
        var otherOrder = h.Orders.Add(otherTenantId, h.BranchId);
        h.FeatureFlags.EnabledFor = tenantId => tenantId == h.TenantId;

        Assert.True((await h.Service.GetReceiptDocumentAsync(ownOrder.OrderId)).IsSuccess);
        Assert.True((await h.Service.UpdateSettingsAsync(h.BranchId, Change())).IsSuccess);

        h.Tenant.Id = otherTenantId;
        var receipt = await h.Service.GetReceiptDocumentAsync(otherOrder.OrderId);
        Assert.Equal("printing.feature_disabled", receipt.Failure!.Code);
        var write = await h.Service.UpdateSettingsAsync(h.BranchId, Change());
        Assert.Equal("printing.feature_disabled", write.Failure!.Code);
        Assert.True((await h.Service.GetSettingsAsync(h.BranchId)).IsSuccess);
    }

    [Fact]
    public async Task Empty_tenant_fails_closed_at_the_gate_without_evaluating()
    {
        using var h = new PrintingHarness();
        h.Branches.Add(Guid.Empty, h.BranchId);
        h.Tenant.Id = Guid.Empty;

        var write = await h.Service.UpdateSettingsAsync(h.BranchId, Change());
        Assert.False(write.IsSuccess);
        Assert.Equal("printing.feature_disabled", write.Failure!.Code);
        Assert.Empty(h.FeatureFlags.Evaluations);
    }
}
