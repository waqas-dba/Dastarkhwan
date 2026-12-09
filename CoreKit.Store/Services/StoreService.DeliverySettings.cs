using CoreKit.Store.Contracts;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Branch delivery settings (D-118, F1/F4): the dedicated operation that
/// sets a branch's flat delivery fee and its delivery service-area radius.
/// Both values are per-branch operational configuration (delivery is
/// dispatched per branch) and change only through here (STR-SEC-008) —
/// never through the full-replace branch operation. Orders read them
/// through IBranchOrderingSettingsReader and snapshot what they use onto
/// each order at placement, so a change here affects only orders placed
/// afterwards.
///
/// Check order (the shared branch-write discipline, as the channel
/// operation): fresh store.manage → T-3 → store resolution (a Closed store
/// freezes branch writes) → branch resolution (foreign ≡ missing, 404) →
/// validation → the Closed-branch freeze → no-change shortcut → audit row
/// → save. Validation: the fee must satisfy the module's D-100 money rule
/// (≥ 0, ≤ 2dp — reject, never round); the radius, when set, must be a
/// positive distance of at most two decimal places and at most 20,000 km
/// (half Earth's circumference — a larger radius is meaningless, and the
/// bound also keeps the value comfortably inside the numeric(8,2) column).
/// </summary>
public sealed partial class StoreService
{
    public async Task<StoreResult<StoreBranchDto>> UpdateBranchDeliverySettingsAsync(
        Guid branchId, UpdateBranchDeliverySettingsRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreBranchDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<StoreBranchDto>("store.validation", "Delivery settings are required.");
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();

        // Shape validation (FluentValidation Stage 4) at the position the former
        // inline checks ran, in the same order: UpdateBranchDeliverySettingsRequestValidator
        // lifts the fee money rule (delegating to ValidateStoreMoney) and the radius
        // range/scale rule verbatim.
        if (await FirstValidationErrorAsync(_updateDeliverySettingsValidator, request, ct) is { } validation)
            return Fail<StoreBranchDto>("store.validation", validation);

        if (row.Status == StoreBranchStatus.Closed)
            return Fail<StoreBranchDto>("store.invalid_transition",
                "A Closed branch's delivery settings can no longer be changed.", 409);

        // No change requested: success with no save and no audit row.
        if (request.DeliveryFeeAmount == row.DeliveryFeeAmount
            && request.DeliveryRadiusKm == row.DeliveryRadiusKm)
            return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));

        row.DeliveryFeeAmount = request.DeliveryFeeAmount;
        row.DeliveryRadiusKm = request.DeliveryRadiusKm;
        Touch(row);
        StageBranchAudit(store!, row, "branch.delivery_settings_updated", null);
        if (await TrySaveAsync<StoreBranchDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Delivery settings updated for branch {BranchId} of tenant {TenantId}.",
            row.Id, tenantId);
        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
    }
}
