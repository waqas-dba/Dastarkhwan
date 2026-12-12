using CoreKit.Store.Contracts;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Store discount-approval threshold (D-124, B-03): the dedicated operation
/// that sets the store-wide percentage above which an order discount needs
/// the discounts.approve permission at placement (enforced in Orders'
/// discount guard). The threshold lives on the STORE, beside the tax rate
/// (one business = one discount policy), and changes only through here
/// (STR-SEC-008) — never through the full-replace profile operation.
/// Orders read it through IBranchOrderingSettingsReader and snapshot it
/// onto each discounted order at placement, so a change here affects only
/// orders placed afterwards.
///
/// Check order (the dedicated-operation discipline, mirroring the tax
/// operation): fresh store.manage → tenant context → T-3 → store
/// resolution → validation → no-change shortcut → audit row → save.
/// Validation: null clears the tier; a set value must lie in 0–100 with at
/// most two decimal places (reject, never round — the D-100 posture
/// applied to a percentage); anything else is store.validation.
/// </summary>
public sealed partial class StoreService
{
    public async Task<StoreResult<StoreDto>> UpdateStoreDiscountThresholdAsync(
        UpdateStoreDiscountThresholdRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StoreDto>(StorePermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (request is null) return Fail<StoreDto>("store.validation", "Discount threshold details are required.");
        if (CurrentTenantId is not { } tenantId) return Fail<StoreDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StoreDto>(tenantId, ct) is { } suspended) return suspended;
        var row = await CurrentStoreRowAsync(tenantId, ct);
        if (row is null) return Fail<StoreDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<StoreDto>(row) is { } closed) return closed;

        // Shape validation (FluentValidation Stage 4) at the position the former
        // inline range/scale check ran: UpdateStoreDiscountThresholdRequestValidator
        // lifts it verbatim (null stays valid — it clears the tier).
        if (await FirstValidationErrorAsync(_updateDiscountThresholdValidator, request, ct) is { } validation)
            return Fail<StoreDto>("store.validation", validation);

        // No change requested: success with no save and no audit row (the
        // standing dedicated-operation precedent).
        if (request.DiscountApprovalThresholdPercent == row.DiscountApprovalThresholdPercent)
            return StoreResult<StoreDto>.Success(ToDto(row));

        row.DiscountApprovalThresholdPercent = request.DiscountApprovalThresholdPercent;
        Touch(row);
        StageAudit(row, "store.discount_threshold_updated", null);
        if (await TrySaveAsync<StoreDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Discount approval threshold updated for store {StoreId} of tenant {TenantId} to {Threshold}.",
            row.Id, tenantId, row.DiscountApprovalThresholdPercent);
        return StoreResult<StoreDto>.Success(ToDto(row));
    }
}
