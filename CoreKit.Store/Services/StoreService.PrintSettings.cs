using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Branch print settings (printer module MVP, 2026-12-19): the
/// dedicated operation pair for the branch print policy — receipt and
/// kitchen-ticket printing on/off, logo on the receipt, and the
/// receipt footer line. The four columns are configuration state and
/// change only through here (STR-SEC-008), never through the
/// full-replace branch operation. All default ON / no footer, so an
/// existing branch wakes up printing exactly as before. Paper width
/// is deliberately absent: it is a fact of the printer attached to
/// one device, kept on that device by the frontend, never branch
/// policy. No entitlement gates printing — it is core daily ops, not
/// a plan feature.
///
/// Check order mirrors the sibling dedicated operations. READ: any-of
/// store.view | orders.view | kitchen.view preamble (the
/// delivery-settings read precedent — the cashier/kitchen print
/// actions must honour the enabled flags without store.view) → store
/// resolution → branch resolution (foreign ≡ missing, 404) → the
/// branch guard (any of the three permissions held tenant-wide or
/// for THIS branch; another branch's grant refuses, 403). WRITE:
/// fresh store.manage | branches.manage preamble → store resolution
/// (a Closed store freezes branch writes) → branch resolution →
/// GuardBranchWriteAsync (tenant store.manage, or branches.manage
/// for THIS branch — the channels precedent, so a Branch Manager
/// configures their own branch) → footer shape validation → the
/// Closed-branch freeze → no-change shortcut → audit row → save.
/// </summary>
public sealed partial class StoreService
{
    public async Task<StoreResult<BranchPrintSettingsDto>> GetBranchPrintSettingsAsync(
        Guid branchId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchPrintSettingsDto>(
            fresh: false, ct,
            StorePermissionNames.View, StorePermissionNames.OrdersView,
            StorePermissionNames.KitchenView);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<BranchPrintSettingsDto>(tenantId, forWrite: false, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<BranchPrintSettingsDto>();
        if (await GuardBranchPrintViewAsync<BranchPrintSettingsDto>(row.Id, ct) is { } branchGuard)
            return branchGuard;
        return StoreResult<BranchPrintSettingsDto>.Success(ToPrintSettingsDto(row));
    }

    public async Task<StoreResult<BranchPrintSettingsDto>> UpdateBranchPrintSettingsAsync(
        Guid branchId, UpdateBranchPrintSettingsRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchPrintSettingsDto>(
            fresh: true, ct, StorePermissionNames.Manage, StorePermissionNames.BranchManage);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<BranchPrintSettingsDto>("store.validation", "Print settings are required.");
        var (store, storeFailure) = await BranchStoreAsync<BranchPrintSettingsDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<BranchPrintSettingsDto>();
        if (await GuardBranchWriteAsync<BranchPrintSettingsDto>(branchId, ct) is { } branchWriteGuard)
            return branchWriteGuard;

        // Shape validation (FluentValidation Stage 4): the footer cap;
        // the toggles accept every combination.
        if (await FirstValidationErrorAsync(_updatePrintSettingsValidator, request, ct) is { } validation)
            return Fail<BranchPrintSettingsDto>("store.validation", validation);

        if (row.Status == StoreBranchStatus.Closed)
            return Fail<BranchPrintSettingsDto>("store.invalid_transition",
                "A Closed branch's print settings can no longer be changed.", 409);

        // A blank footer clears back to the built-in thank-you line.
        var footer = CleanText(request.ReceiptFooterText);
        // No change requested: success with no save and no audit row.
        if (request.ReceiptPrintingEnabled == row.ReceiptPrintingEnabled
            && request.KitchenPrintingEnabled == row.KitchenPrintingEnabled
            && request.ShowLogoOnReceipt == row.ShowLogoOnReceipt
            && footer == row.ReceiptFooterText)
            return StoreResult<BranchPrintSettingsDto>.Success(ToPrintSettingsDto(row));

        row.ReceiptPrintingEnabled = request.ReceiptPrintingEnabled;
        row.KitchenPrintingEnabled = request.KitchenPrintingEnabled;
        row.ShowLogoOnReceipt = request.ShowLogoOnReceipt;
        row.ReceiptFooterText = footer;
        Touch(row);
        StageBranchAudit(store!, row, "branch.print_settings_updated", null);
        if (await TrySaveAsync<BranchPrintSettingsDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Print settings updated for branch {BranchId} of tenant {TenantId}.",
            row.Id, tenantId);
        return StoreResult<BranchPrintSettingsDto>.Success(ToPrintSettingsDto(row));
    }

    /// <summary>Printer module MVP: the print-settings read's branch
    /// guard — any of store.view / orders.view / kitchen.view held
    /// tenant-wide or for THIS branch (HasPermissionForBranchAsync
    /// composes both legs). Another branch's grant refuses. An
    /// unwired branch guard passes, exactly like GuardBranchViewAsync
    /// (the preamble's permission check already ran).</summary>
    private async Task<StoreResult<T>?> GuardBranchPrintViewAsync<T>(Guid branchId, CancellationToken ct)
    {
        if (IsSystemCall || _branchGuard is null) return null;
        foreach (var permission in new[]
                 {
                     StorePermissionNames.View, StorePermissionNames.OrdersView,
                     StorePermissionNames.KitchenView
                 })
        {
            if (await _branchGuard.HasPermissionForBranchAsync(branchId, permission, fresh: false, ct))
                return null;
        }
        return Fail<T>(ForbiddenCode, ForbiddenMessage, 403);
    }

    private static BranchPrintSettingsDto ToPrintSettingsDto(StoreBranch row) => new(
        row.Id, row.ReceiptPrintingEnabled, row.KitchenPrintingEnabled,
        row.ShowLogoOnReceipt, row.ReceiptFooterText);
}
