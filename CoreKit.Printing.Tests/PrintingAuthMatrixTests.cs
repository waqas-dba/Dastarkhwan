using CoreKit.Printing.Contracts;
using Xunit;

namespace CoreKit.Printing.Tests;

/// <summary>
/// The D-173 auth matrix, pinned at the service layer (the endpoint
/// gates mirror it): settings read any-of store.view | orders.view |
/// kitchen.view own-branch; settings write fresh store.manage |
/// branches.manage own-branch; receipt document orders.view
/// own-branch; kitchen document kitchen.view | orders.view
/// own-branch — a kitchen.view-only holder works, and another
/// branch's grant never crosses.
/// </summary>
public sealed class PrintingAuthMatrixTests
{
    [Theory]
    [InlineData(PrintingPermissionNames.StoreView)]
    [InlineData(PrintingPermissionNames.OrdersView)]
    [InlineData(PrintingPermissionNames.KitchenView)]
    public async Task Settings_read_accepts_each_of_the_three_view_permissions(string permission)
    {
        using var h = new PrintingHarness();
        h.OnlyTenantPermissions(permission);
        var result = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.True(result.IsSuccess, result.Failure?.Code);
    }

    [Fact]
    public async Task Settings_read_refuses_a_caller_with_none_of_the_three()
    {
        using var h = new PrintingHarness();
        h.OnlyTenantPermissions("catalog.view");
        var result = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.Equal("printing.forbidden", result.Failure!.Code);
        Assert.Equal(403, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Branch_only_reader_reads_own_branch_and_is_refused_another()
    {
        using var h = new PrintingHarness();
        h.OnlyTenantPermissions();
        h.BranchGuard.BranchGrants.Add((h.BranchId, PrintingPermissionNames.KitchenView));

        var own = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.True(own.IsSuccess, own.Failure?.Code);

        var other = await h.Service.GetSettingsAsync(h.OtherBranchId);
        Assert.Equal("printing.forbidden", other.Failure!.Code);
    }

    [Fact]
    public async Task Branch_manager_writes_own_branch_only()
    {
        using var h = new PrintingHarness();
        h.OnlyTenantPermissions();
        h.BranchGuard.BranchGrants.Add((h.BranchId, PrintingPermissionNames.BranchManage));

        var own = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateBranchPrintSettingsRequest(false, true, true));
        Assert.True(own.IsSuccess, own.Failure?.Code);

        var other = await h.Service.UpdateSettingsAsync(h.OtherBranchId,
            new UpdateBranchPrintSettingsRequest(false, true, true));
        Assert.Equal("printing.forbidden", other.Failure!.Code);
    }

    [Fact]
    public async Task Tenant_store_manager_writes_any_branch_fresh()
    {
        using var h = new PrintingHarness();
        h.OnlyTenantPermissions(PrintingPermissionNames.StoreManage);
        var result = await h.Service.UpdateSettingsAsync(h.OtherBranchId,
            new UpdateBranchPrintSettingsRequest(false, true, true));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Contains(PrintingPermissionNames.StoreManage, h.Permissions.FreshChecks);
    }

    [Fact]
    public async Task Write_refuses_view_only_holders()
    {
        using var h = new PrintingHarness();
        h.OnlyTenantPermissions(
            PrintingPermissionNames.StoreView,
            PrintingPermissionNames.OrdersView,
            PrintingPermissionNames.KitchenView);
        var result = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateBranchPrintSettingsRequest(false, true, true));
        Assert.Equal("printing.forbidden", result.Failure!.Code);
    }

    [Fact]
    public async Task Kitchen_view_only_reads_the_kitchen_document_but_not_the_receipt()
    {
        using var h = new PrintingHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        h.OnlyTenantPermissions(PrintingPermissionNames.KitchenView);

        var kitchen = await h.Service.GetKitchenDocumentAsync(order.OrderId);
        Assert.True(kitchen.IsSuccess, kitchen.Failure?.Code);

        var receipt = await h.Service.GetReceiptDocumentAsync(order.OrderId);
        Assert.Equal("printing.forbidden", receipt.Failure!.Code);
    }

    [Fact]
    public async Task Orders_view_reads_both_documents()
    {
        using var h = new PrintingHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        h.OnlyTenantPermissions(PrintingPermissionNames.OrdersView);

        Assert.True((await h.Service.GetReceiptDocumentAsync(order.OrderId)).IsSuccess);
        Assert.True((await h.Service.GetKitchenDocumentAsync(order.OrderId)).IsSuccess);
    }

    [Fact]
    public async Task Store_view_alone_reads_neither_document()
    {
        using var h = new PrintingHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        h.OnlyTenantPermissions(PrintingPermissionNames.StoreView);

        Assert.Equal("printing.forbidden",
            (await h.Service.GetReceiptDocumentAsync(order.OrderId)).Failure!.Code);
        Assert.Equal("printing.forbidden",
            (await h.Service.GetKitchenDocumentAsync(order.OrderId)).Failure!.Code);
    }

    [Fact]
    public async Task Branch_only_kitchen_holder_is_narrowed_to_the_orders_branch()
    {
        using var h = new PrintingHarness();
        var ownOrder = h.Orders.Add(h.TenantId, h.BranchId);
        var otherOrder = h.Orders.Add(h.TenantId, h.OtherBranchId);
        h.OnlyTenantPermissions();
        h.BranchGuard.BranchGrants.Add((h.BranchId, PrintingPermissionNames.KitchenView));

        Assert.True((await h.Service.GetKitchenDocumentAsync(ownOrder.OrderId)).IsSuccess);
        var other = await h.Service.GetKitchenDocumentAsync(otherOrder.OrderId);
        Assert.Equal("printing.forbidden", other.Failure!.Code);
    }

    [Fact]
    public async Task Branch_only_cashier_is_narrowed_on_the_receipt_document()
    {
        using var h = new PrintingHarness();
        var ownOrder = h.Orders.Add(h.TenantId, h.BranchId);
        var otherOrder = h.Orders.Add(h.TenantId, h.OtherBranchId);
        h.OnlyTenantPermissions();
        h.BranchGuard.BranchGrants.Add((h.BranchId, PrintingPermissionNames.OrdersView));

        Assert.True((await h.Service.GetReceiptDocumentAsync(ownOrder.OrderId)).IsSuccess);
        var other = await h.Service.GetReceiptDocumentAsync(otherOrder.OrderId);
        Assert.Equal("printing.forbidden", other.Failure!.Code);
    }

    [Fact]
    public async Task Foreign_or_missing_order_is_not_found_for_both_documents()
    {
        using var h = new PrintingHarness();
        var foreign = h.Orders.Add(Guid.NewGuid(), h.BranchId);

        var receipt = await h.Service.GetReceiptDocumentAsync(foreign.OrderId);
        Assert.Equal("printing.not_found", receipt.Failure!.Code);
        Assert.Equal(404, receipt.Failure.HttpStatus);

        var kitchen = await h.Service.GetKitchenDocumentAsync(Guid.NewGuid());
        Assert.Equal("printing.not_found", kitchen.Failure!.Code);
    }
}
