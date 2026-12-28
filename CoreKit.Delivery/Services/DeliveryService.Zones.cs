using System.Globalization;
using CoreKit.Delivery.Contracts;
using CoreKit.Delivery.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Delivery.Services;

/// <summary>Platform-configurable delivery limits (appsettings "Delivery"
/// section, env Delivery__MaxZonePolygonPoints /
/// Delivery__MaxZoneRadiusMeters). MaxZonePolygonPoints is the ONE
/// vertex rule both sides use: the zones API returns it and the editor
/// mirrors it. MaxZoneRadiusMeters caps a NEW or GROWN circle zone's
/// radius (default 100,000 m = 100 km — a generous city-and-surrounds
/// delivery reach for the Pakistan/AJK launch market; the former
/// in-code 20,000 km ceiling was not a real limit). A stored radius
/// over today's cap is grandfathered exactly like an over-cap polygon
/// ring: it may be saved unchanged, shrunk, or switched back on, never
/// grown past its stored size — lowering the cap never traps a shop's
/// existing area. There is no other hard radius maximum in code; the
/// column itself is numeric(8,2) km.</summary>
public sealed class DeliveryOptions
{
    public int MaxZonePolygonPoints { get; set; } = 100;
    public int MaxZoneRadiusMeters { get; set; } = 100_000;
    // 100 is the VERTEX cap (owner default, E-05): config may lower it
    // for a smaller deployment but never raise it past 100 — zone COUNT
    // is the plan entitlement's job, not this setting's. Stored rings
    // over the cap stay grandfathered (save unchanged/shrink).
    internal int EffectiveMaxPolygonPoints =>
        Math.Clamp(MaxZonePolygonPoints, 3, 100);
    // A non-positive configured cap is a misconfiguration, not a
    // deliberate "no circles" switch (the plan allowance owns that):
    // fall back to the documented default instead of blocking every
    // circle zone.
    internal int EffectiveMaxZoneRadiusMeters =>
        MaxZoneRadiusMeters > 0 ? MaxZoneRadiusMeters : 100_000;
    internal decimal EffectiveMaxZoneRadiusKm =>
        EffectiveMaxZoneRadiusMeters / 1000m;
}

/// <summary>
/// Multiple delivery zones per branch. Zones are the geometry truth once
/// a branch has any zone row; the former single radius/polygon columns on
/// the settings row are kept frozen as the pre-migration record (rollback
/// + audit) and mirrored only for the legacy-origin zone. Eligibility:
/// inside ANY active zone = eligible (edge counts inside); zones exist
/// but none active = fail closed; no zones at all = the legacy
/// radius/polygon area if one is configured, else fail closed —
/// never address-only/unlimited (E-04/OB-06).
/// </summary>
public sealed partial class DeliveryService
{
    internal int MaxPolygonPoints => _options.EffectiveMaxPolygonPoints;

    /// <summary>The per-branch advisory lock serializing every operation
    /// that changes the branch's zone count (zone create, legacy-settings
    /// first-area creation). Callers must already hold a transaction; on
    /// non-PostgreSQL providers the call is skipped and the count check
    /// alone arbitrates (the CreateZoneAsync precedent).</summary>
    private async Task TakeZoneLockAsync(Guid tenantId, Guid branchId, CancellationToken ct)
    {
        if (_db.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL") return;
        var lockKey = $"delivery:zones:{tenantId:N}:{branchId:N}";
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
    }

    internal static DeliveryZoneDto ToZoneDto(DeliveryZone zone) => new(
        zone.Id, zone.BranchId, zone.Name, zone.ShapeType,
        ParsePolygon(zone.PolygonJson), zone.RadiusKm, zone.IsActive,
        zone.IsLegacyOrigin, zone.ConcurrencyStamp, zone.CreatedAtUtc,
        zone.UpdatedAtUtc);

    private Task<List<DeliveryZone>> ZoneRowsAsync(
        Guid tenantId, Guid branchId, bool tracking, CancellationToken ct)
    {
        var q = _db.Zones.IgnoreQueryFilters();
        if (!tracking) q = q.AsNoTracking();
        return q.Where(x => x.TenantId == tenantId && x.BranchId == branchId)
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
    }

    private async Task<DeliveryZoneLimitDto> ZoneLimitAsync(Guid tenantId, CancellationToken ct)
    {
        if (_entitlements is null) return DeliveryZoneLimitDto.NotConfigured;
        try { return await _entitlements.GetZoneLimitAsync(tenantId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return DeliveryZoneLimitDto.NotConfigured;
        }
    }

    private static DeliveryZoneAllowanceDto Allowance(
        DeliveryZoneLimitDto limit, int used) => new(
        limit.Configured, limit.Unlimited, limit.Unlimited ? 0 : limit.Limit,
        used, !limit.Unlimited && used > limit.Limit);

    private static string? NormalizeZoneShape(string? shape)
    {
        var clean = shape?.Trim().ToLowerInvariant();
        return clean is DeliveryZoneShapeTypes.Polygon or DeliveryZoneShapeTypes.Circle
            ? clean : null;
    }

    /// <summary>Shape validation shared by create/update. Grandfathering:
    /// a stored ring over today's cap may be saved unchanged or shrunk —
    /// only growth past max(cap, stored distinct count) is refused, so
    /// pre-cap areas stay editable instead of becoming read-only traps.</summary>
    private string? ValidateZoneShape(string shape,
        IReadOnlyList<GeoPointDto>? polygon, decimal? radiusKm,
        DeliveryBranchFactsDto branch, int grandfatheredDistinct = 0,
        decimal grandfatheredRadiusKm = 0m)
    {
        if (shape == DeliveryZoneShapeTypes.Polygon)
        {
            if (radiusKm is not null)
                return "A drawn delivery area does not take a distance. Clear the distance or choose a circle area.";
            return ValidatePolygon(polygon, MaxPolygonPoints, grandfatheredDistinct);
        }
        if (polygon is { Count: > 0 })
            return "A circle delivery area does not take a drawn shape. Clear the shape or choose a drawn area.";
        var radiusCapKm = Math.Max(_options.EffectiveMaxZoneRadiusKm, grandfatheredRadiusKm);
        if (radiusKm is not { } radius || radius <= 0m || radius > radiusCapKm
            || decimal.Round(radius, 2) != radius)
            return $"The delivery distance must be a positive number of kilometres up to {radiusCapKm.ToString("0.##", CultureInfo.InvariantCulture)} with at most two decimal places.";
        if (branch.Latitude is null || branch.Longitude is null)
            return "Put the pin on your branch on the map first — a circle delivery area is measured from the branch place.";
        return null;
    }

    private async Task<(DeliveryBranchFactsDto? Branch, DeliveryResult<T>? Failure)>
        ZoneBranchAsync<T>(Guid tenantId, Guid branchId, CancellationToken ct)
    {
        var branch = _branches is null
            ? null : await _branches.GetBranchAsync(tenantId, branchId, ct);
        if (branch is null)
            return (null, Fail<T>("delivery.not_found", "Branch was not found.", 404));
        return (branch, null);
    }

    /// <summary>OB-06 keep-complete: on an OPEN branch with delivery
    /// on, the last turned-on delivery area may not be deleted or
    /// switched off — delivery would show yet refuse every address.
    /// Turn another area on, turn delivery off, or suspend first.
    /// Draft/Suspended branches and delivery-off branches are
    /// unrestricted.</summary>
    private async Task<DeliveryResult<T>?> LastActiveAreaFailureAsync<T>(
        Guid tenantId, DeliveryBranchFactsDto branch, Guid zoneId, CancellationToken ct)
    {
        if (!branch.IsBranchActive) return null;
        var settings = await SettingsRowAsync(tenantId, branch.BranchId, tracking: false, ct);
        if (settings?.Enabled != true) return null;
        var otherActive = await _db.Zones.IgnoreQueryFilters().AnyAsync(
            x => x.TenantId == tenantId && x.BranchId == branch.BranchId
                 && x.IsActive && x.Id != zoneId, ct);
        return otherActive
            ? null
            : Fail<T>("delivery.incomplete",
                "This is the only delivery area turned on, and delivery is on for this open branch. Turn another area on first, turn delivery off, or suspend the branch.", 409);
    }

    private static DeliveryResult<T>? ZoneClosedFailure<T>(DeliveryBranchFactsDto branch)
        => branch.IsStoreClosed
            ? Fail<T>("delivery.invalid_transition",
                "The store is Closed; its branches can no longer be changed.", 409)
            : branch.IsBranchClosed
                ? Fail<T>("delivery.invalid_transition",
                    "A Closed branch's delivery areas can no longer be changed.", 409)
                : null;

    public async Task<DeliveryResult<DeliveryZonesDto>> ListZonesAsync(
        Guid branchId, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAnyAsync<DeliveryZonesDto>(
            new[] { DeliveryPermissionNames.SettingsManage, DeliveryPermissionNames.BoardView }, ct);
        if (failure is not null) return failure;
        var (branch, branchFailure) = await ZoneBranchAsync<DeliveryZonesDto>(tenantId, branchId, ct);
        if (branchFailure is not null) return branchFailure;
        if (_branchGuard is not null
            && !await _branchGuard.HasTenantPermissionAsync(DeliveryPermissionNames.SettingsManage, fresh: false, ct)
            && await GuardBranchAsync<DeliveryZonesDto>(branchId, DeliveryPermissionNames.BoardView, fresh: false, ct) is { } guard)
            return guard;
        var zones = await ZoneRowsAsync(tenantId, branchId, tracking: false, ct);
        var limit = await ZoneLimitAsync(tenantId, ct);
        return DeliveryResult<DeliveryZonesDto>.Success(new DeliveryZonesDto(
            branchId, zones.Select(ToZoneDto).ToArray(),
            Allowance(limit, zones.Count), MaxPolygonPoints,
            _options.EffectiveMaxZoneRadiusMeters));
    }

    public async Task<DeliveryResult<DeliveryZoneDto>> CreateZoneAsync(
        Guid branchId, CreateDeliveryZoneRequest request, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAnyAsync<DeliveryZoneDto>(
            new[] { DeliveryPermissionNames.SettingsManage, DeliveryPermissionNames.BranchManage }, ct, fresh: true);
        if (failure is not null) return failure;
        if (await GuardBranchWriteAsync<DeliveryZoneDto>(branchId, ct) is { } writeGuard) return writeGuard;
        if (request is null)
            return Fail<DeliveryZoneDto>("delivery.validation", "Delivery area details are required.");
        if (await FirstValidationErrorAsync(_createZoneValidator, request, ct) is { } validation)
            return Fail<DeliveryZoneDto>("delivery.validation", validation);
        var (branch, branchFailure) = await ZoneBranchAsync<DeliveryZoneDto>(tenantId, branchId, ct);
        if (branchFailure is not null) return branchFailure;
        if (ZoneClosedFailure<DeliveryZoneDto>(branch!) is { } closed) return closed;
        var shape = NormalizeZoneShape(request.ShapeType)!;
        if (ValidateZoneShape(shape, request.Polygon, request.RadiusKm, branch!) is { } shapeProblem)
            return Fail<DeliveryZoneDto>("delivery.validation", shapeProblem);

        // J-07 (H-04): allowance resolved INSIDE the per-branch advisory
        // lock, immediately before the count — the store.max_branches
        // precedent (VER-STORE-001). Resolving before queueing let every
        // create waiting on the lock serialize against a limit captured
        // before a downgrade committed. The entitlement reader cannot
        // join this transaction, so one in-flight create may linearize
        // before a downgrade committing after its resolution; queued
        // creates behind it revalidate.
        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            await TakeZoneLockAsync(tenantId, branchId, ct);
            var limit = await ZoneLimitAsync(tenantId, ct);
            var used = await _db.Zones.IgnoreQueryFilters()
                .CountAsync(x => x.TenantId == tenantId && x.BranchId == branchId, ct);
            if (!limit.Unlimited && used >= limit.Limit)
            {
                await tx.RollbackAsync(ct);
                return Fail<DeliveryZoneDto>("delivery.zone_limit_reached",
                    limit.Configured
                        ? $"Your plan allows {limit.Limit} delivery area(s) for each branch and this branch already has {used}. Delete an area or upgrade your plan to add more."
                        : "Your plan does not include delivery areas yet. Please upgrade your plan to add a delivery area.",
                    409);
            }
            var zone = new DeliveryZone
            {
                Id = Guid.NewGuid(), TenantId = tenantId, BranchId = branchId,
                Name = request.Name.Trim(), ShapeType = shape,
                PolygonJson = shape == DeliveryZoneShapeTypes.Polygon
                    ? SerializePolygon(request.Polygon!) : null,
                RadiusKm = shape == DeliveryZoneShapeTypes.Circle ? request.RadiusKm : null,
                IsActive = request.IsActive, IsLegacyOrigin = false,
                CreatedAtUtc = UtcNow, CreatedBy = ActorId
            };
            _db.Zones.Add(zone);
            StageAudit(tenantId, branchId, "delivery.zone_created", "delivery_zone", zone.Id, zone.Name);
            if (await TrySaveAsync<DeliveryZoneDto>(ct) is { } conflict)
            {
                await tx.RollbackAsync(ct);
                return conflict;
            }
            await tx.CommitAsync(ct);
            return DeliveryResult<DeliveryZoneDto>.Success(ToZoneDto(zone));
        });
    }

    public async Task<DeliveryResult<DeliveryZoneDto>> UpdateZoneAsync(
        Guid branchId, Guid zoneId, UpdateDeliveryZoneRequest request, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAnyAsync<DeliveryZoneDto>(
            new[] { DeliveryPermissionNames.SettingsManage, DeliveryPermissionNames.BranchManage }, ct, fresh: true);
        if (failure is not null) return failure;
        if (await GuardBranchWriteAsync<DeliveryZoneDto>(branchId, ct) is { } writeGuard) return writeGuard;
        if (request is null)
            return Fail<DeliveryZoneDto>("delivery.validation", "Delivery area details are required.");
        if (await FirstValidationErrorAsync(_updateZoneValidator, request, ct) is { } validation)
            return Fail<DeliveryZoneDto>("delivery.validation", validation);
        var (branch, branchFailure) = await ZoneBranchAsync<DeliveryZoneDto>(tenantId, branchId, ct);
        if (branchFailure is not null) return branchFailure;
        if (ZoneClosedFailure<DeliveryZoneDto>(branch!) is { } closed) return closed;
        // Tenant+branch scoped: a zone of another branch/tenant is missing.
        var zone = await _db.Zones.IgnoreQueryFilters().FirstOrDefaultAsync(
            x => x.Id == zoneId && x.TenantId == tenantId && x.BranchId == branchId, ct);
        if (zone is null)
            return Fail<DeliveryZoneDto>("delivery.not_found", "Delivery area was not found.", 404);
        if (request.ExpectedConcurrencyStamp is { } expected && expected != zone.ConcurrencyStamp)
            return Fail<DeliveryZoneDto>("delivery.concurrency_conflict",
                "The delivery area was changed by someone else; reload and retry.", 409);
        var shape = NormalizeZoneShape(request.ShapeType)!;
        var storedDistinct = ParsePolygon(zone.PolygonJson)?.Distinct().Count() ?? 0;
        if (ValidateZoneShape(shape, request.Polygon, request.RadiusKm, branch!,
                grandfatheredDistinct: storedDistinct,
                grandfatheredRadiusKm: zone.RadiusKm ?? 0m) is { } shapeProblem)
            return Fail<DeliveryZoneDto>("delivery.validation", shapeProblem);
        if (zone.IsActive && !request.IsActive
            && await LastActiveAreaFailureAsync<DeliveryZoneDto>(tenantId, branch!, zoneId, ct) is { } lastArea)
            return lastArea;
        zone.Name = request.Name.Trim();
        zone.ShapeType = shape;
        zone.PolygonJson = shape == DeliveryZoneShapeTypes.Polygon
            ? SerializePolygon(request.Polygon!) : null;
        zone.RadiusKm = shape == DeliveryZoneShapeTypes.Circle ? request.RadiusKm : null;
        zone.IsActive = request.IsActive;
        zone.UpdatedAtUtc = UtcNow;
        zone.UpdatedBy = ActorId;
        zone.ConcurrencyStamp = Guid.NewGuid();
        StageAudit(tenantId, branchId, "delivery.zone_updated", "delivery_zone", zone.Id, zone.Name);
        if (await TrySaveAsync<DeliveryZoneDto>(ct) is { } conflict) return conflict;
        return DeliveryResult<DeliveryZoneDto>.Success(ToZoneDto(zone));
    }

    public async Task<DeliveryResult<DeliveryZoneDto>> SetZoneActiveAsync(
        Guid branchId, Guid zoneId, bool isActive, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAnyAsync<DeliveryZoneDto>(
            new[] { DeliveryPermissionNames.SettingsManage, DeliveryPermissionNames.BranchManage }, ct, fresh: true);
        if (failure is not null) return failure;
        if (await GuardBranchWriteAsync<DeliveryZoneDto>(branchId, ct) is { } writeGuard) return writeGuard;
        var (branch, branchFailure) = await ZoneBranchAsync<DeliveryZoneDto>(tenantId, branchId, ct);
        if (branchFailure is not null) return branchFailure;
        if (ZoneClosedFailure<DeliveryZoneDto>(branch!) is { } closed) return closed;
        var zone = await _db.Zones.IgnoreQueryFilters().FirstOrDefaultAsync(
            x => x.Id == zoneId && x.TenantId == tenantId && x.BranchId == branchId, ct);
        if (zone is null)
            return Fail<DeliveryZoneDto>("delivery.not_found", "Delivery area was not found.", 404);
        if (isActive)
        {
            // An empty/invalid area can never switch on (defense in depth:
            // writes already validate, migrated rows are re-checked here).
            var shape = NormalizeZoneShape(zone.ShapeType);
            var problem = shape is null
                ? "This delivery area is not valid. Edit it before turning it on."
                : ValidateZoneShape(shape, ParsePolygon(zone.PolygonJson), zone.RadiusKm,
                    branch!, ParsePolygon(zone.PolygonJson)?.Distinct().Count() ?? 0,
                    grandfatheredRadiusKm: zone.RadiusKm ?? 0m);
            if (problem is not null)
                return Fail<DeliveryZoneDto>("delivery.validation", problem);
        }
        if (zone.IsActive && !isActive
            && await LastActiveAreaFailureAsync<DeliveryZoneDto>(tenantId, branch!, zoneId, ct) is { } lastArea)
            return lastArea;
        if (zone.IsActive != isActive)
        {
            zone.IsActive = isActive;
            zone.UpdatedAtUtc = UtcNow;
            zone.UpdatedBy = ActorId;
            zone.ConcurrencyStamp = Guid.NewGuid();
            StageAudit(tenantId, branchId,
                isActive ? "delivery.zone_activated" : "delivery.zone_deactivated",
                "delivery_zone", zone.Id, zone.Name);
            if (await TrySaveAsync<DeliveryZoneDto>(ct) is { } conflict) return conflict;
        }
        return DeliveryResult<DeliveryZoneDto>.Success(ToZoneDto(zone));
    }

    public async Task<DeliveryResult<bool>> DeleteZoneAsync(
        Guid branchId, Guid zoneId, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAnyAsync<bool>(
            new[] { DeliveryPermissionNames.SettingsManage, DeliveryPermissionNames.BranchManage }, ct, fresh: true);
        if (failure is not null) return failure;
        if (await GuardBranchWriteAsync<bool>(branchId, ct) is { } writeGuard) return writeGuard;
        var (branch, branchFailure) = await ZoneBranchAsync<bool>(tenantId, branchId, ct);
        if (branchFailure is not null) return branchFailure;
        if (ZoneClosedFailure<bool>(branch!) is { } closed) return closed;
        var zone = await _db.Zones.IgnoreQueryFilters().FirstOrDefaultAsync(
            x => x.Id == zoneId && x.TenantId == tenantId && x.BranchId == branchId, ct);
        if (zone is null)
            return Fail<bool>("delivery.not_found", "Delivery area was not found.", 404);
        if (zone.IsActive
            && await LastActiveAreaFailureAsync<bool>(tenantId, branch!, zoneId, ct) is { } lastArea)
            return lastArea;
        // Safe delete: orders snapshot zone id+name by value (no FK), so
        // history is untouched. Deleting the LAST zone also clears the
        // frozen legacy geometry columns: otherwise eligibility would
        // resurrect the deleted area from the pre-migration record. The
        // With no area left the quote fails closed (E-04/OB-06,
        // no_delivery_area) — deleting the last area stops delivery,
        // it never widens it, until a new area is set.
        var remaining = await _db.Zones.IgnoreQueryFilters()
            .CountAsync(x => x.TenantId == tenantId && x.BranchId == branchId && x.Id != zoneId, ct);
        _db.Zones.Remove(zone);
        if (remaining == 0)
        {
            var settings = await SettingsRowAsync(tenantId, branchId, tracking: true, ct);
            if (settings is not null)
            {
                settings.RadiusKm = null;
                settings.AreaType = DeliveryAreaTypes.Radius;
                settings.PolygonJson = null;
                settings.UpdatedAtUtc = UtcNow;
                settings.UpdatedBy = ActorId;
                settings.ConcurrencyStamp = Guid.NewGuid();
            }
        }
        StageAudit(tenantId, branchId, "delivery.zone_deleted", "delivery_zone", zone.Id, zone.Name);
        if (await TrySaveAsync<bool>(ct) is { } conflict) return conflict;
        return DeliveryResult<bool>.Success(true);
    }

    /// <summary>First active zone containing the pin, or null. OVERLAP
    /// RULE (deterministic): zones are evaluated in the ZoneRowsAsync
    /// order — CreatedAtUtc ascending, then Id — and the FIRST active
    /// zone containing the pin is the match reported/snapshotted;
    /// overlapping zones never stack (the delivery fee is the branch's
    /// one flat fee, charged once, no per-zone pricing). Circle zones
    /// measure haversine distance from the branch pin and the edge
    /// counts inside (distance &lt;= radius); polygon edges/vertices
    /// count inside (GeoPolygon). A missing branch pin fails a circle
    /// zone closed, never open; an unrecognized stored shape matches
    /// nothing.</summary>
    internal static DeliveryZone? MatchZone(IReadOnlyList<DeliveryZone> zones,
        DeliveryBranchFactsDto branch, decimal latitude, decimal longitude)
    {
        foreach (var zone in zones.Where(z => z.IsActive))
        {
            if (zone.ShapeType == DeliveryZoneShapeTypes.Polygon)
            {
                if (GeoPolygon.Contains(ParsePolygon(zone.PolygonJson), latitude, longitude))
                    return zone;
            }
            else if (zone.ShapeType == DeliveryZoneShapeTypes.Circle
                     && zone.RadiusKm is { } radius
                     && branch.Latitude is { } branchLat && branch.Longitude is { } branchLon
                     && GeoDistance.DistanceKm(branchLat, branchLon, latitude, longitude)
                        <= (double)radius)
            {
                return zone;
            }
        }
        return null;
    }
}
