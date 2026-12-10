using System.Text.Json;
using CoreKit.Store.Contracts;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Branch delivery settings (D-118, F1/F4; extended by the completion
/// program, A6): the dedicated operation that sets a branch's flat
/// delivery fee, its delivery service-area radius, and — A6 — the
/// service-area SHAPE: "radius" (the default; the D-118 behaviour,
/// byte-for-byte) or "polygon", where the branch's own drawn ring
/// replaces the circle. All values are per-branch operational
/// configuration (delivery is dispatched per branch) and change only
/// through here (STR-SEC-008) — never through the full-replace branch
/// operation. Orders read them through IBranchOrderingSettingsReader
/// and snapshot what they use onto each order at placement, so a change
/// here affects only orders placed afterwards.
///
/// Check order (the shared branch-write discipline, as the channel
/// operation): fresh store.manage → T-3 → store resolution (a Closed
/// store freezes branch writes) → branch resolution (foreign ≡ missing,
/// 404) → validation → the Closed-branch freeze → no-change shortcut →
/// audit row → save. Validation: the fee must satisfy the module's
/// D-100 money rule (≥ 0, ≤ 2dp — reject, never round); the radius, when
/// set, must be a positive distance of at most two decimal places and
/// at most 20,000 km (half Earth's circumference — a larger radius is
/// meaningless, and the bound also keeps the value comfortably inside
/// the numeric(8,2) column); the area type must be one of the two
/// known values; a supplied polygon must have at least three points,
/// each in range.
///
/// Polygon replace semantics: a null polygon in the request means
/// "keep the stored ring" — a pre-A6 client that sends only fee +
/// radius (its area type reads null ⇒ radius) can never silently wipe
/// a drawn area, and switching radius → polygon → radius loses nothing.
/// In polygon mode the EFFECTIVE ring (the request's, or the kept one)
/// must exist: polygon mode with no ring anywhere is store.validation,
/// because an area that contains nothing would fail every placement
/// closed and read exactly like a bug.
/// </summary>
public sealed partial class StoreService
{
    /// <summary>Normalizes a requested area type to its stored spelling:
    /// null/blank ⇒ "radius" (the backward-compatible default); matching
    /// is case-insensitive; anything else ⇒ null (invalid). Internal so
    /// the delivery-settings validator delegates to it verbatim.</summary>
    internal static string? NormalizeDeliveryAreaType(string? areaType)
    {
        if (string.IsNullOrWhiteSpace(areaType)) return DeliveryAreaTypes.Radius;
        var clean = areaType.Trim().ToLowerInvariant();
        return clean is DeliveryAreaTypes.Radius or DeliveryAreaTypes.Polygon ? clean : null;
    }

    /// <summary>The polygon shape rule (A6): at least three points, every
    /// latitude in [-90, 90], every longitude in [-180, 180]. The ring is
    /// treated as closed by GeoPolygon, so a repeated first point is
    /// accepted but never required. Internal so the delivery-settings
    /// validator delegates to it verbatim.</summary>
    internal static string? ValidateDeliveryPolygon(IReadOnlyList<GeoPointDto>? polygon)
    {
        if (polygon is null) return "A delivery polygon is required.";
        if (polygon.Count < 3) return "A delivery polygon must have at least three points.";
        foreach (var point in polygon)
        {
            if (point.Latitude is < -90m or > 90m)
                return "Every delivery polygon latitude must be between -90 and 90.";
            if (point.Longitude is < -180m or > 180m)
                return "Every delivery polygon longitude must be between -180 and 180.";
        }
        return null;
    }

    /// <summary>Serializes a ring to its stored JSON (the GeoPointDto
    /// converter pins the [lat,lng] pair shape in storage too).</summary>
    internal static string SerializeDeliveryPolygon(IReadOnlyList<GeoPointDto> polygon)
        => JsonSerializer.Serialize(polygon);

    /// <summary>Parses a stored ring back; null or unparseable ⇒ null
    /// (the read posture fails closed in Orders' seam, like a radius
    /// with no branch marker). Internal: StoreResolver uses it for the
    /// ordering-settings read.</summary>
    internal static IReadOnlyList<GeoPointDto>? ParseDeliveryPolygon(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<List<GeoPointDto>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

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
        // lifts the fee money rule (delegating to ValidateStoreMoney), the radius
        // range/scale rule, and the A6 area-type/polygon rules verbatim.
        if (await FirstValidationErrorAsync(_updateDeliverySettingsValidator, request, ct) is { } validation)
            return Fail<StoreBranchDto>("store.validation", validation);

        // The effective ring: the request's polygon when supplied, else
        // the stored one (null in the request means "keep"). Polygon mode
        // with no effective ring is the one cross-field rule the shape
        // validator cannot see, checked here at the same position.
        var areaType = NormalizeDeliveryAreaType(request.DeliveryAreaType)!;
        var effectivePolygon = request.DeliveryPolygon ?? ParseDeliveryPolygon(row.DeliveryPolygonJson);
        if (areaType == DeliveryAreaTypes.Polygon && effectivePolygon is null)
            return Fail<StoreBranchDto>("store.validation",
                "A polygon delivery area requires a polygon: draw the area or switch the area type back to radius.");
        var effectivePolygonJson = effectivePolygon is null ? null : SerializeDeliveryPolygon(effectivePolygon);

        if (row.Status == StoreBranchStatus.Closed)
            return Fail<StoreBranchDto>("store.invalid_transition",
                "A Closed branch's delivery settings can no longer be changed.", 409);

        // No change requested: success with no save and no audit row.
        if (request.DeliveryFeeAmount == row.DeliveryFeeAmount
            && request.DeliveryRadiusKm == row.DeliveryRadiusKm
            && areaType == row.DeliveryAreaType
            && effectivePolygonJson == row.DeliveryPolygonJson)
            return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));

        row.DeliveryFeeAmount = request.DeliveryFeeAmount;
        row.DeliveryRadiusKm = request.DeliveryRadiusKm;
        row.DeliveryAreaType = areaType;
        row.DeliveryPolygonJson = effectivePolygonJson;
        Touch(row);
        StageBranchAudit(store!, row, "branch.delivery_settings_updated", null);
        if (await TrySaveAsync<StoreBranchDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Delivery settings updated for branch {BranchId} of tenant {TenantId}.",
            row.Id, tenantId);
        return StoreResult<StoreBranchDto>.Success(ToBranchDto(row, store!));
    }
}
