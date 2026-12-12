using CoreKit.Store.Contracts;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Store service-charge rate (D-133, A-05): the dedicated operation that
/// sets the store-wide service-charge percentage. The rate lives on the
/// STORE (one business = one service-charge policy) and changes only
/// through here (STR-SEC-008) — never through the full-replace profile
/// operation. Orders read the rate through IBranchOrderingSettingsReader
/// and snapshot it onto each order at placement, so a change here
/// affects only orders placed afterwards.
///
/// Check order (the dedicated-operation discipline, copied from the tax
/// operation): fresh store.manage → tenant context → T-3 → store
/// resolution → validation → no-change shortcut → audit row → save.
/// Validation: the rate must lie in 0–100 with at most two decimal
/// places (reject, never round — the D-100 posture applied to a
/// percentage); anything else is store.validation.
/// </summary>
public sealed partial class StoreService
{
    public async Task<StoreResult<StoreDto>> UpdateStoreServiceChargeAsync(
        UpdateStoreServiceChargeRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StoreDto>(StorePermissionNames.Manage, fresh: true, ct) is { } denied) return denied;
        if (request is null) return Fail<StoreDto>("store.validation", "Service charge details are required.");
        if (CurrentTenantId is not { } tenantId) return Fail<StoreDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StoreDto>(tenantId, ct) is { } suspended) return suspended;
        var row = await CurrentStoreRowAsync(tenantId, ct);
        if (row is null) return Fail<StoreDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<StoreDto>(row) is { } closed) return closed;

        // Shape validation (FluentValidation Stage 4) at the position the former
        // inline range/scale check ran: UpdateStoreServiceChargeRequestValidator lifts it verbatim.
        if (await FirstValidationErrorAsync(_updateServiceChargeValidator, request, ct) is { } validation)
            return Fail<StoreDto>("store.validation", validation);

        // No change requested: success with no save and no audit row (the
        // standing dedicated-operation precedent).
        if (request.ServiceChargeRatePercent == row.ServiceChargeRatePercent)
            return StoreResult<StoreDto>.Success(ToDto(row));

        row.ServiceChargeRatePercent = request.ServiceChargeRatePercent;
        Touch(row);
        StageAudit(row, "store.service_charge_updated", null);
        if (await TrySaveAsync<StoreDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Service charge rate updated for store {StoreId} of tenant {TenantId} to {ServiceChargeRatePercent}%.",
            row.Id, tenantId, row.ServiceChargeRatePercent);
        return StoreResult<StoreDto>.Success(ToDto(row));
    }
}
