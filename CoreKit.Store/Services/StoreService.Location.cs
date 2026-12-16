using CoreKit.Store.Contracts;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Store primary location (map editor, 2026-12-16): the main store's
/// ONE pin, stored on the store row itself — exactly one per tenant
/// because there is exactly one store (D-048). Separate from every
/// branch pin (branches keep their own markers) and from the
/// store/building boundary shape; it never decides delivery
/// eligibility (branch zones do) and is not part of the completeness
/// gate. Same guard discipline as the profile/boundary writes: fresh
/// store.manage, tenant-scoped row only, Closed store frozen, one
/// audit row per mutation, concurrency stamp rotated by Touch.
/// </summary>
public sealed partial class StoreService
{
    public async Task<StoreResult<StoreDto>> UpdateStoreLocationAsync(
        UpdateStoreLocationRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StoreDto>(StorePermissionNames.Manage, fresh: true, ct) is { } denied)
            return denied;
        if (request is null)
            return Fail<StoreDto>("store.validation", "Store location details are required.");
        if (CurrentTenantId is not { } tenantId)
            return Fail<StoreDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StoreDto>(tenantId, ct) is { } suspended)
            return suspended;
        // Tenant query filter + explicit TenantId predicate: another
        // tenant's store is indistinguishable from a missing one.
        var row = await CurrentStoreRowAsync(tenantId, ct);
        if (row is null)
            return Fail<StoreDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<StoreDto>(row) is { } closed) return closed;
        if (await FirstValidationErrorAsync(_updateStoreLocationValidator, request, ct) is { } validation)
            return Fail<StoreDto>("store.validation", validation);

        row.Latitude = request.Latitude;
        row.Longitude = request.Longitude;
        Touch(row);
        StageAudit(row, "store.location_updated", null);
        if (await TrySaveAsync<StoreDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation(
            "Store location updated for store {StoreId} of tenant {TenantId}.",
            row.Id, tenantId);
        return StoreResult<StoreDto>.Success(ToDto(row));
    }
}
