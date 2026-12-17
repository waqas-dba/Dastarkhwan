using System.Text.Json;
using CoreKit.Delivery.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Store/building boundary (owner ruling 2026-12-16): ONE boundary per
/// store — a circle or one drawn polygon — owned by the Store, stored
/// separately from branch delivery zones and from every branch pin. It
/// describes the building/site; it never decides delivery eligibility
/// (zones do) and it is not part of the completeness gate (the branch
/// pin remains the mandatory location). Edited from branch setup/detail
/// as a clearly-labelled store-level setting. Same guard discipline as
/// the tax operation: read store.view, writes fresh store.manage,
/// Closed store frozen, one audit row per mutation.
/// </summary>
public sealed partial class StoreService
{
    private static StoreBoundaryDto ToBoundaryDto(StoreBoundary row) => new(
        row.StoreId, row.ShapeType, row.CenterLatitude, row.CenterLongitude,
        row.RadiusKm, ParseBoundaryPolygon(row.PolygonJson), row.IsActive,
        row.ConcurrencyStamp);

    private static IReadOnlyList<GeoPointDto>? ParseBoundaryPolygon(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<List<GeoPointDto>>(json); }
        catch (JsonException) { return null; }
    }

    private Task<StoreBoundary?> BoundaryRowAsync(Domain.Store store, CancellationToken ct)
        => _db.Boundaries.FirstOrDefaultAsync(
            x => x.StoreId == store.Id && x.TenantId == store.TenantId, ct);

    public async Task<StoreResult<StoreBoundaryDto?>> GetStoreBoundaryAsync(
        CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StoreBoundaryDto?>(StorePermissionNames.View, fresh: false, ct) is { } denied)
            return denied;
        if (CurrentTenantId is not { } tenantId)
            return Fail<StoreBoundaryDto?>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StoreBoundaryDto?>(tenantId, ct) is { } suspended)
            return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null)
            return Fail<StoreBoundaryDto?>("store.not_found", "This tenant has no store yet.", 404);
        var row = await BoundaryRowAsync(store, ct);
        return StoreResult<StoreBoundaryDto?>.Success(
            row is null ? null : ToBoundaryDto(row));
    }

    public async Task<StoreResult<StoreBoundaryDto>> SaveStoreBoundaryAsync(
        SaveStoreBoundaryRequest request, CancellationToken ct = default)
    {
        if (await GuardTenantAsync<StoreBoundaryDto>(StorePermissionNames.Manage, fresh: true, ct) is { } denied)
            return denied;
        if (request is null)
            return Fail<StoreBoundaryDto>("store.validation", "Boundary details are required.");
        if (CurrentTenantId is not { } tenantId)
            return Fail<StoreBoundaryDto>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<StoreBoundaryDto>(tenantId, ct) is { } suspended)
            return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null)
            return Fail<StoreBoundaryDto>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<StoreBoundaryDto>(store) is { } closed) return closed;
        var row = await BoundaryRowAsync(store, ct);
        // Cap BEFORE shape (2026-12-16, delivery-settings twin): the
        // validator shape-checks with the ring's own size grandfathered
        // (it cannot know the stored ring or configured cap), so an
        // oversize self-crossing ring would be refused for crossing
        // after the O(n^2) check instead of for its size. Refuse a
        // changed ring over max(cap, stored) first, GeoPolygon's own
        // cap wording; re-saving the stored ring stays exempt.
        var storedPolygon = ParseBoundaryPolygon(row?.PolygonJson);
        if (request.ShapeType?.Trim().ToLowerInvariant() == StoreBoundaryShapeTypes.Polygon
            && request.Polygon is { } suppliedPolygon
            && !(storedPolygon is not null && suppliedPolygon.SequenceEqual(storedPolygon)))
        {
            var distinctCap = Math.Max(_maxBoundaryPolygonPoints,
                storedPolygon?.Distinct().Count() ?? 0);
            if (suppliedPolygon.Distinct().Count() > distinctCap
                || suppliedPolygon.Count > distinctCap + 1)
                return Fail<StoreBoundaryDto>("store.validation",
                    $"A delivery area can have at most {_maxBoundaryPolygonPoints} corners. Please draw it again with fewer corners.");
        }
        if (await FirstValidationErrorAsync(_saveBoundaryValidator, request, ct) is { } validation)
            return Fail<StoreBoundaryDto>("store.validation", validation);

        var shape = request.ShapeType!.Trim().ToLowerInvariant(); // validator above guarantees a shape
        if (request.ExpectedConcurrencyStamp is { } expected
            && expected != (row?.ConcurrencyStamp ?? Guid.Empty))
            return Fail<StoreBoundaryDto>("store.concurrency_conflict",
                "The shop boundary was changed by someone else; reload and retry.", 409);
        if (shape == StoreBoundaryShapeTypes.Polygon)
        {
            // Vertex cap (Delivery:MaxZonePolygonPoints, same platform
            // cap as delivery areas) with grandfathering for a stored
            // over-cap ring.
            var storedDistinct = ParseBoundaryPolygon(row?.PolygonJson)?.Distinct().Count() ?? 0;
            if (GeoPolygon.Validate(request.Polygon, _maxBoundaryPolygonPoints,
                    grandfatheredDistinct: storedDistinct)
                is { } problem)
                return Fail<StoreBoundaryDto>("store.validation", problem);
        }

        row ??= new StoreBoundary
        {
            Id = Guid.NewGuid(), TenantId = tenantId, StoreId = store.Id,
            CreatedAtUtc = UtcNow, CreatedBy = ActorId
        };
        if (row.Id != Guid.Empty && _db.Entry(row).State == EntityState.Detached)
            _db.Boundaries.Add(row);
        row.ShapeType = shape;
        row.CenterLatitude = shape == StoreBoundaryShapeTypes.Circle
            ? request.CenterLatitude : null;
        row.CenterLongitude = shape == StoreBoundaryShapeTypes.Circle
            ? request.CenterLongitude : null;
        row.RadiusKm = shape == StoreBoundaryShapeTypes.Circle ? request.RadiusKm : null;
        row.PolygonJson = shape == StoreBoundaryShapeTypes.Polygon
            ? JsonSerializer.Serialize(request.Polygon) : null;
        row.IsActive = request.IsActive;
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
        StageAudit(store, "store.boundary_saved", shape);
        if (await TrySaveAsync<StoreBoundaryDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation(
            "Store boundary saved for store {StoreId} of tenant {TenantId} ({Shape}).",
            store.Id, tenantId, shape);
        return StoreResult<StoreBoundaryDto>.Success(ToBoundaryDto(row));
    }

    public async Task<StoreResult<bool>> DeleteStoreBoundaryAsync(
        CancellationToken ct = default)
    {
        if (await GuardTenantAsync<bool>(StorePermissionNames.Manage, fresh: true, ct) is { } denied)
            return denied;
        if (CurrentTenantId is not { } tenantId)
            return Fail<bool>("tenant.required", "A resolved tenant is required.", 400);
        if (await GuardTenantActiveAsync<bool>(tenantId, ct) is { } suspended)
            return suspended;
        var store = await CurrentStoreRowAsync(tenantId, ct);
        if (store is null)
            return Fail<bool>("store.not_found", "This tenant has no store yet.", 404);
        if (ClosedStoreFreeze<bool>(store) is { } closed) return closed;
        var row = await BoundaryRowAsync(store, ct);
        if (row is null) return StoreResult<bool>.Success(true); // idempotent
        _db.Boundaries.Remove(row);
        StageAudit(store, "store.boundary_deleted", null);
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        return StoreResult<bool>.Success(true);
    }
}
