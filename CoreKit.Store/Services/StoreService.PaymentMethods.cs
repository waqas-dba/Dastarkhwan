using CoreKit.Store.Contracts;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Branch payment methods (D-125, B-07): the dedicated operation that sets
/// which payment methods a branch accepts — cash at the counter and cash
/// on delivery only (D-149; no manual-transfer/online order payment).
/// configuration (payment is collected per branch) and change only through
/// here (STR-SEC-008) — never through the full-replace branch operation.
/// Both default ON at branch creation. Orders read
/// them through IBranchOrderingSettingsReader and validate a placement's
/// stated payment intent against them; the toggles never gate recording a
/// payment on an already-placed order.
///
/// Check order (the shared branch-write discipline, as the delivery-settings
/// operation): fresh store.manage → T-3 → store resolution (a Closed store
/// freezes branch writes) → branch resolution (foreign ≡ missing, 404) →
/// the Closed-branch freeze → no-change shortcut → audit row → save. There
/// is no value validation: the request is three booleans, every combination
/// is legal (a branch may even turn all three off — it then refuses every
/// intent-stating placement while intent-less placements still work,
/// exactly the pre-B-07 default posture).
/// </summary>
public sealed partial class StoreService
{
    public async Task<StoreResult<StoreBranchDto>> UpdateBranchPaymentMethodsAsync(
        Guid branchId, UpdateBranchPaymentMethodsRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreBranchDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<StoreBranchDto>("store.validation", "Payment methods are required.");
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();

        // Shape validation (FluentValidation Stage 4): UpdateBranchPaymentMethodsRequestValidator
        // is deliberately rule-free (three booleans, every combination legal — see the
        // file header), so this execution point can never fail today; it exists so the
        // operation validates through the same service-boundary point as every operation.
        if (await FirstValidationErrorAsync(_updatePaymentMethodsValidator, request, ct) is { } validation)
            return Fail<StoreBranchDto>("store.validation", validation);

        if (row.Status == StoreBranchStatus.Closed)
            return Fail<StoreBranchDto>("store.invalid_transition",
                "A Closed branch's payment methods can no longer be changed.", 409);

        if (row.Status == StoreBranchStatus.Active
            && !request.CashAtCounterEnabled && !request.CashOnDeliveryEnabled)
            return Fail<StoreBranchDto>("store.incomplete", "An open branch must keep at least one way for customers to pay. Suspend the branch first if you need to turn both off.", 409);
        // OB-07 keep-complete: each open channel keeps its payment leg.
        if (row.Status == StoreBranchStatus.Active
            && !request.CashAtCounterEnabled
            && (row.TakeawayEnabled || row.DineInEnabled))
            return Fail<StoreBranchDto>("store.incomplete", "Takeaway or dine-in is on for this open branch, so cash at the counter must stay on. Turn those channels off first, or suspend the branch.", 409);
        if (row.Status == StoreBranchStatus.Active
            && !request.CashOnDeliveryEnabled
            && _delivery is not null
            && (await _delivery.GetSettingsForBranchSystemAsync(tenantId, branchId, ct))?.Enabled == true)
            return Fail<StoreBranchDto>("store.incomplete", "Delivery is on for this open branch, so cash on delivery must stay on. Turn delivery off first, or suspend the branch.", 409);
        // No change requested: success with no save and no audit row.
        if (request.CashAtCounterEnabled == row.CashAtCounterEnabled
            && request.CashOnDeliveryEnabled == row.CashOnDeliveryEnabled)
            return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));

        row.CashAtCounterEnabled = request.CashAtCounterEnabled;
        row.CashOnDeliveryEnabled = request.CashOnDeliveryEnabled;
        Touch(row);
        StageBranchAudit(store!, row, "branch.payment_methods_updated", null);
        if (await TrySaveAsync<StoreBranchDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Payment methods updated for branch {BranchId} of tenant {TenantId}.",
            row.Id, tenantId);
        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
    }
}
