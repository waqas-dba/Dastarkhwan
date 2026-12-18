using CoreKit.Store.Contracts;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Branch session settings (D-126, B-14): the dedicated operation that sets
/// a branch's dine-in table-session lifetime, following the delivery-settings
/// pattern exactly (STR-SEC-008 — its own operation, never a field on the
/// full-replace branch record). Orders read the lifetime through
/// IBranchOrderingSettingsReader when a session is OPENED and snapshot the
/// resulting ExpiresAtUtc onto that session, so a change here affects only
/// sessions opened afterwards — a sitting already in progress keeps the
/// lifetime it started with.
///
/// Check order (the shared branch-write discipline): fresh store.manage →
/// T-3 → store resolution (a Closed store freezes branch writes) → branch
/// resolution (foreign ≡ missing, 404) → validation → the Closed-branch
/// freeze → no-change shortcut → audit row → save. Validation: a whole
/// number of hours between 1 and 24 (Q-06: sitting-scale cap — a
/// session shorter than an hour cannot serve a sitting, and a day is
/// beyond any sitting's life; longer windows only extend how long a
/// photographed QR stays useful against one sitting).
/// </summary>
public sealed partial class StoreService
{
    public async Task<StoreResult<StoreBranchDto>> UpdateBranchSessionSettingsAsync(
        Guid branchId, UpdateBranchSessionSettingsRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<StoreBranchDto>(StorePermissionNames.Manage, fresh: true, ct);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<StoreBranchDto>("store.validation", "Session settings are required.");
        var (store, storeFailure) = await BranchStoreAsync<StoreBranchDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<StoreBranchDto>();

        // Shape validation (FluentValidation Stage 4) at the position the former
        // inline range check ran: UpdateBranchSessionSettingsRequestValidator lifts it verbatim.
        if (await FirstValidationErrorAsync(_updateSessionSettingsValidator, request, ct) is { } validation)
            return Fail<StoreBranchDto>("store.validation", validation);

        if (row.Status == StoreBranchStatus.Closed)
            return Fail<StoreBranchDto>("store.invalid_transition",
                "A Closed branch's session settings can no longer be changed.", 409);

        // No change requested: success with no save and no audit row.
        if (request.TableSessionLifetimeHours == row.TableSessionLifetimeHours)
            return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));

        row.TableSessionLifetimeHours = request.TableSessionLifetimeHours;
        Touch(row);
        StageBranchAudit(store!, row, "branch.session_settings_updated", null);
        if (await TrySaveAsync<StoreBranchDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Session settings updated for branch {BranchId} of tenant {TenantId}.",
            row.Id, tenantId);
        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
    }
}
