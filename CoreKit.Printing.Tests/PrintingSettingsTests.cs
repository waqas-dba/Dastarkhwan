using CoreKit.Printing.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Printing.Tests;

/// <summary>
/// Branch print policy in its owning module (D-173, moved from
/// StorePrintSettingsTests with behaviour parity): defaults with no
/// row, lazy row on first write, no-change without save/audit,
/// footer trim/clear/cap, Closed freeze, audit
/// branch.print_settings_updated exactly once per actual change.
/// </summary>
public sealed class PrintingSettingsTests
{
    [Fact]
    public async Task No_row_reads_as_the_defaults()
    {
        using var h = new PrintingHarness();
        var result = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.True(result.Value!.ReceiptPrintingEnabled);
        Assert.True(result.Value.KitchenPrintingEnabled);
        Assert.True(result.Value.ShowLogoOnReceipt);
        Assert.Null(result.Value.ReceiptFooterText);
        Assert.Equal(0, await h.Db.BranchSettings.CountAsync());
    }

    [Fact]
    public async Task Update_persists_trims_the_footer_and_audits_once()
    {
        using var h = new PrintingHarness();
        var result = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateBranchPrintSettingsRequest(false, true, false, "  Visit again soon!  "));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.False(result.Value!.ReceiptPrintingEnabled);
        Assert.True(result.Value.KitchenPrintingEnabled);
        Assert.False(result.Value.ShowLogoOnReceipt);
        Assert.Equal("Visit again soon!", result.Value.ReceiptFooterText);

        var row = await h.Db.BranchSettings.SingleAsync();
        Assert.Equal(h.TenantId, row.TenantId);
        Assert.Equal(h.BranchId, row.BranchId);
        Assert.Equal("Visit again soon!", row.ReceiptFooterText);

        var audit = await h.Db.AuditLogs.SingleAsync();
        Assert.Equal("branch.print_settings_updated", audit.Operation);
        Assert.Equal("branch", audit.EntityType);
        Assert.Equal(h.BranchId.ToString("N"), audit.EntityId);
        Assert.Equal(h.BranchId, audit.BranchId);
        Assert.Equal(h.Actor, audit.ActorId);

        // The read now serves the stored policy.
        var read = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.Equal(result.Value, read.Value);
    }

    [Fact]
    public async Task No_change_update_succeeds_without_a_row_or_audit()
    {
        using var h = new PrintingHarness();
        var result = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateBranchPrintSettingsRequest(true, true, true, null));
        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(0, await h.Db.BranchSettings.CountAsync());
        Assert.Equal(0, await h.Db.AuditLogs.CountAsync());
    }

    [Fact]
    public async Task Blank_footer_clears_back_to_the_built_in_line()
    {
        using var h = new PrintingHarness();
        await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateBranchPrintSettingsRequest(true, true, true, "Shukriya"));
        var cleared = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateBranchPrintSettingsRequest(true, true, true, "   "));
        Assert.True(cleared.IsSuccess, cleared.Failure?.Code);
        Assert.Null(cleared.Value!.ReceiptFooterText);
        Assert.Null((await h.Db.BranchSettings.SingleAsync()).ReceiptFooterText);
        Assert.Equal(2, await h.Db.AuditLogs.CountAsync());
    }

    [Fact]
    public async Task Footer_at_the_cap_is_accepted_and_over_the_cap_is_a_field_error()
    {
        using var h = new PrintingHarness();
        var atCap = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateBranchPrintSettingsRequest(true, true, true, new string('x', 120)));
        Assert.True(atCap.IsSuccess, atCap.Failure?.Code);

        var over = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateBranchPrintSettingsRequest(true, true, true, new string('x', 121)));
        Assert.False(over.IsSuccess);
        Assert.Equal("printing.validation", over.Failure!.Code);
        Assert.Equal(400, over.Failure.HttpStatus);
        Assert.Contains(over.Failure.FieldErrors!,
            e => e.Field == "receiptFooterText");
    }

    [Fact]
    public async Task Missing_or_foreign_branch_is_not_found_on_read_and_write()
    {
        using var h = new PrintingHarness();
        var foreignTenant = Guid.NewGuid();
        var foreignBranch = Guid.NewGuid();
        h.Branches.Add(foreignTenant, foreignBranch);

        var read = await h.Service.GetSettingsAsync(foreignBranch);
        Assert.Equal("printing.not_found", read.Failure!.Code);
        Assert.Equal(404, read.Failure.HttpStatus);

        var write = await h.Service.UpdateSettingsAsync(foreignBranch,
            new UpdateBranchPrintSettingsRequest(false, false, false));
        Assert.Equal("printing.not_found", write.Failure!.Code);

        var missing = await h.Service.GetSettingsAsync(Guid.NewGuid());
        Assert.Equal("printing.not_found", missing.Failure!.Code);
    }

    [Fact]
    public async Task Closed_store_freezes_the_write_with_409()
    {
        using var h = new PrintingHarness();
        var closedBranch = Guid.NewGuid();
        h.Branches.Add(h.TenantId, closedBranch, storeClosed: true);
        var result = await h.Service.UpdateSettingsAsync(closedBranch,
            new UpdateBranchPrintSettingsRequest(false, true, true));
        Assert.Equal("printing.invalid_transition", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
        Assert.Equal(0, await h.Db.BranchSettings.CountAsync());
        Assert.Equal(0, await h.Db.AuditLogs.CountAsync());
    }

    [Fact]
    public async Task Closed_branch_freezes_the_write_with_409_but_still_reads()
    {
        using var h = new PrintingHarness();
        var closedBranch = Guid.NewGuid();
        h.Branches.Add(h.TenantId, closedBranch, branchClosed: true);
        var write = await h.Service.UpdateSettingsAsync(closedBranch,
            new UpdateBranchPrintSettingsRequest(false, true, true));
        Assert.Equal("printing.invalid_transition", write.Failure!.Code);
        Assert.Equal(409, write.Failure.HttpStatus);

        var read = await h.Service.GetSettingsAsync(closedBranch);
        Assert.True(read.IsSuccess, read.Failure?.Code);
    }

    [Fact]
    public async Task Suspended_tenant_is_refused_fail_closed()
    {
        using var h = new PrintingHarness();
        h.TenantStatus.Active = false;
        var read = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.Equal("printing.tenant_suspended", read.Failure!.Code);
        Assert.Equal(403, read.Failure.HttpStatus);
        var write = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateBranchPrintSettingsRequest(false, true, true));
        Assert.Equal("printing.tenant_suspended", write.Failure!.Code);
    }

    [Fact]
    public async Task Purge_deletes_settings_and_retains_audit()
    {
        using var h = new PrintingHarness();
        await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateBranchPrintSettingsRequest(false, true, true, "Shukriya"));
        await h.Service.PurgeTenantDataAsync(h.TenantId);
        Assert.Equal(0, await h.Db.BranchSettings.IgnoreQueryFilters().CountAsync());
        Assert.Equal(1, await h.Db.AuditLogs.IgnoreQueryFilters().CountAsync());
        // Idempotent.
        await h.Service.PurgeTenantDataAsync(h.TenantId);
    }
}
