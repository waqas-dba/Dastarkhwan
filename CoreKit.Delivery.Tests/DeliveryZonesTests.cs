using CoreKit.Delivery.Contracts;
using Xunit;

namespace CoreKit.Delivery.Tests;

/// <summary>Multiple delivery zones: CRUD, plan allowance, polygon rules
/// (incl. the 100-corner cap + grandfathering), eligibility across zones,
/// tenant/branch isolation, and the matched-zone snapshot facts.</summary>
public sealed class DeliveryZonesTests
{
    private static readonly GeoPointDto[] Square =
    {
        new(31.50m, 74.34m), new(31.50m, 74.38m), new(31.54m, 74.38m), new(31.54m, 74.34m)
    };
    private static readonly GeoPointDto[] FarSquare =
    {
        new(31.60m, 74.44m), new(31.60m, 74.48m), new(31.64m, 74.48m), new(31.64m, 74.44m)
    };

    private static CreateDeliveryZoneRequest PolygonZone(string name, GeoPointDto[] ring, bool active = true)
        => new(name, DeliveryZoneShapeTypes.Polygon, ring, null, active);

    [Fact]
    public async Task Create_list_update_deactivate_delete_round_trip()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, false, 3);
        var created = await h.Service.CreateZoneAsync(h.BranchId, PolygonZone("City centre", Square));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        Assert.Equal("City centre", created.Value!.Name);
        Assert.True(created.Value.IsActive);

        var list = await h.Service.ListZonesAsync(h.BranchId);
        Assert.True(list.IsSuccess);
        Assert.Single(list.Value!.Zones);
        Assert.Equal(1, list.Value.Allowance.Used);
        Assert.Equal(3, list.Value.Allowance.Limit);
        Assert.False(list.Value.Allowance.OverLimit);
        Assert.Equal(100, list.Value.MaxPolygonPoints);

        var updated = await h.Service.UpdateZoneAsync(h.BranchId, created.Value.Id,
            new UpdateDeliveryZoneRequest("Old city", DeliveryZoneShapeTypes.Polygon, FarSquare));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        Assert.Equal("Old city", updated.Value!.Name);

        var off = await h.Service.SetZoneActiveAsync(h.BranchId, created.Value.Id, false);
        Assert.False(off.Value!.IsActive);
        var on = await h.Service.SetZoneActiveAsync(h.BranchId, created.Value.Id, true);
        Assert.True(on.Value!.IsActive);

        var deleted = await h.Service.DeleteZoneAsync(h.BranchId, created.Value.Id);
        Assert.True(deleted.IsSuccess);
        Assert.Empty((await h.Service.ListZonesAsync(h.BranchId)).Value!.Zones);
    }

    [Fact]
    public async Task Allowance_blocks_creation_beyond_plan_and_when_unconfigured()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = DeliveryZoneLimitDto.NotConfigured;
        // Unconfigured: no new zones (fail closed), plain message.
        var denied = await h.Service.CreateZoneAsync(h.BranchId, PolygonZone("A", Square));
        Assert.False(denied.IsSuccess);
        Assert.Equal("delivery.zone_limit_reached", denied.Failure!.Code);

        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, false, 1);
        Assert.True((await h.Service.CreateZoneAsync(h.BranchId, PolygonZone("A", Square))).IsSuccess);
        var over = await h.Service.CreateZoneAsync(h.BranchId, PolygonZone("B", FarSquare));
        Assert.False(over.IsSuccess);
        Assert.Equal("delivery.zone_limit_reached", over.Failure!.Code);

        // Downgrade: limit drops below used — zones stay, over-limit honest.
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, false, 0);
        var list = await h.Service.ListZonesAsync(h.BranchId);
        Assert.Single(list.Value!.Zones);
        Assert.True(list.Value.Allowance.OverLimit);
    }

    [Fact]
    public async Task Unlimited_allowance_never_blocks()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        for (var i = 0; i < 5; i++)
            Assert.True((await h.Service.CreateZoneAsync(
                h.BranchId, PolygonZone($"Zone {i}", Square))).IsSuccess);
        var list = await h.Service.ListZonesAsync(h.BranchId);
        Assert.True(list.Value!.Allowance.Unlimited);
        Assert.False(list.Value.Allowance.OverLimit);
    }

    [Fact]
    public async Task Invalid_polygons_are_rejected()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        // Fewer than 3 distinct points.
        var few = await h.Service.CreateZoneAsync(h.BranchId,
            PolygonZone("Few", new[] { new GeoPointDto(31.5m, 74.3m), new GeoPointDto(31.5m, 74.3m), new GeoPointDto(31.6m, 74.4m) }));
        Assert.False(few.IsSuccess);
        // Self-intersecting bowtie.
        var bowtie = await h.Service.CreateZoneAsync(h.BranchId, PolygonZone("Bowtie", new[]
        {
            new GeoPointDto(31.50m, 74.34m), new GeoPointDto(31.54m, 74.38m),
            new GeoPointDto(31.50m, 74.38m), new GeoPointDto(31.54m, 74.34m)
        }));
        Assert.False(bowtie.IsSuccess);
        // Out-of-range coordinate.
        var badCoord = await h.Service.CreateZoneAsync(h.BranchId, PolygonZone("Bad", new[]
        {
            new GeoPointDto(91m, 74.34m), new GeoPointDto(31.50m, 74.38m), new GeoPointDto(31.54m, 74.38m)
        }));
        Assert.False(badCoord.IsSuccess);
        // Empty name / unknown shape.
        Assert.False((await h.Service.CreateZoneAsync(h.BranchId, PolygonZone(" ", Square))).IsSuccess);
        Assert.False((await h.Service.CreateZoneAsync(h.BranchId,
            new CreateDeliveryZoneRequest("X", "hexagon", Square))).IsSuccess);
    }

    [Fact]
    public async Task Polygon_over_100_corners_rejected_but_grandfathered_ring_stays_editable()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        var ring101 = Enumerable.Range(0, 101)
            .Select(i => new GeoPointDto(
                31.52m + (decimal)Math.Sin(i * 2 * Math.PI / 101) * 0.02m,
                74.36m + (decimal)Math.Cos(i * 2 * Math.PI / 101) * 0.02m))
            .ToArray();
        var rejected = await h.Service.CreateZoneAsync(h.BranchId, PolygonZone("Big", ring101));
        Assert.False(rejected.IsSuccess);

        // A pre-cap stored ring (seeded directly, as migration would leave
        // a former 200-point area) can be saved unchanged / shrunk.
        var legacy = new CoreKit.Delivery.Domain.DeliveryZone
        {
            Id = Guid.NewGuid(), TenantId = h.TenantId, BranchId = h.BranchId,
            Name = "Old big area", ShapeType = DeliveryZoneShapeTypes.Polygon,
            PolygonJson = System.Text.Json.JsonSerializer.Serialize(ring101),
            IsActive = true, CreatedAtUtc = DateTime.UtcNow
        };
        h.Db.Zones.Add(legacy);
        await h.Db.SaveChangesAsync();
        var renamed = await h.Service.UpdateZoneAsync(h.BranchId, legacy.Id,
            new UpdateDeliveryZoneRequest("Old big area renamed",
                DeliveryZoneShapeTypes.Polygon, ring101));
        Assert.True(renamed.IsSuccess, renamed.Failure?.Message);
    }

    [Fact]
    public async Task Eligibility_checks_all_active_zones_and_reports_the_match()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        await h.EnableAsync(150m);
        var first = (await h.Service.CreateZoneAsync(h.BranchId, PolygonZone("Near", Square))).Value!;
        var second = (await h.Service.CreateZoneAsync(h.BranchId, PolygonZone("Far", FarSquare))).Value!;

        var inFirst = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.52m, 74.36m);
        Assert.True(inFirst.IsAvailable);
        Assert.Equal(first.Id, inFirst.MatchedZoneId);
        Assert.Equal("Near", inFirst.MatchedZoneName);
        Assert.Equal(150m, inFirst.DeliveryFeeAmount);

        var inSecond = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.62m, 74.46m);
        Assert.True(inSecond.IsAvailable);
        Assert.Equal(second.Id, inSecond.MatchedZoneId);

        // On the boundary edge counts as inside.
        var onEdge = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.50m, 74.36m);
        Assert.True(onEdge.IsAvailable);

        var outside = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.70m, 74.60m);
        Assert.False(outside.IsAvailable);
        Assert.Equal("out_of_area", outside.ReasonCode);

        var noPin = await h.Service.QuoteAsync(h.TenantId, h.BranchId, null, null);
        Assert.Equal("pin_required", noPin.ReasonCode);
    }

    [Fact]
    public async Task Inactive_zones_are_excluded_and_none_active_fails_closed()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        await h.EnableAsync(150m, 50m); // legacy radius becomes legacy zone
        var zone = (await h.Service.CreateZoneAsync(
            h.BranchId, PolygonZone("Near", Square, active: false))).Value!;
        // Inactive polygon does not serve; legacy circle zone still does.
        var quote = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.52m, 74.36m);
        Assert.True(quote.IsAvailable);
        Assert.NotEqual(zone.Id, quote.MatchedZoneId);

        // Switch every zone off: fail closed, legacy geometry not revived.
        foreach (var z in (await h.Service.ListZonesAsync(h.BranchId)).Value!.Zones)
            await h.Service.SetZoneActiveAsync(h.BranchId, z.Id, false);
        var closed = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.52m, 74.36m);
        Assert.False(closed.IsAvailable);
        // Q-14: zones exist but none is active, so this is a configuration
        // state (no_delivery_area), not a customer-location failure.
        Assert.Equal("no_delivery_area", closed.ReasonCode);
    }

    [Fact]
    public async Task Circle_zone_measures_from_branch_pin()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        await h.EnableAsync(100m);
        var circle = await h.Service.CreateZoneAsync(h.BranchId,
            new CreateDeliveryZoneRequest("Around shop", DeliveryZoneShapeTypes.Circle, null, 5m));
        Assert.True(circle.IsSuccess, circle.Failure?.Message);
        var inside = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.5374m, 74.3587m);
        Assert.True(inside.IsAvailable);
        Assert.Equal(circle.Value!.Id, inside.MatchedZoneId);
        var outside = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 24.8607m, 67.0011m);
        Assert.False(outside.IsAvailable);
    }

    [Fact]
    public async Task Legacy_radius_and_polygon_settings_become_legacy_zones()
    {
        using var h = new DeliveryHarness();
        var saved = await h.EnableAsync(150m, 5m);
        Assert.NotNull(saved.Zones);
        var legacy = Assert.Single(saved.Zones!);
        Assert.True(legacy.IsLegacyOrigin);
        Assert.Equal(DeliveryZoneShapeTypes.Circle, legacy.ShapeType);
        Assert.Equal(5m, legacy.RadiusKm);
        Assert.Equal(5m, saved.DeliveryRadiusKm);

        var polygonSaved = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null, DeliveryAreaTypes.Polygon, Square));
        Assert.True(polygonSaved.IsSuccess, polygonSaved.Failure?.Message);
        var polygonLegacy = Assert.Single(polygonSaved.Value!.Zones!);
        Assert.Equal(legacy.Id, polygonLegacy.Id);
        Assert.Equal(DeliveryZoneShapeTypes.Polygon, polygonLegacy.ShapeType);
    }

    [Fact]
    public async Task Zones_are_tenant_and_branch_scoped()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        var zone = (await h.Service.CreateZoneAsync(h.BranchId, PolygonZone("Near", Square))).Value!;

        // Another branch of the same tenant cannot touch it.
        var otherBranch = Guid.NewGuid();
        h.Branches.Add(h.TenantId, otherBranch);
        Assert.False((await h.Service.UpdateZoneAsync(otherBranch, zone.Id,
            new UpdateDeliveryZoneRequest("X", DeliveryZoneShapeTypes.Polygon, Square))).IsSuccess);
        Assert.False((await h.Service.DeleteZoneAsync(otherBranch, zone.Id)).IsSuccess);
        Assert.Empty((await h.Service.ListZonesAsync(otherBranch)).Value!.Zones);

        // Another tenant: branch itself is missing.
        var otherTenant = Guid.NewGuid();
        h.Tenant.Id = otherTenant;
        Assert.False((await h.Service.ListZonesAsync(h.BranchId)).IsSuccess);
        Assert.False((await h.Service.DeleteZoneAsync(h.BranchId, zone.Id)).IsSuccess);
        h.Tenant.Id = h.TenantId;
        Assert.Single((await h.Service.ListZonesAsync(h.BranchId)).Value!.Zones);
    }

    [Fact]
    public async Task Zone_writes_need_store_manage()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        h.Permissions.AllowAll = false;
        h.Permissions.Allowed.Add(DeliveryPermissionNames.BoardView);
        Assert.True((await h.Service.ListZonesAsync(h.BranchId)).IsSuccess);
        var denied = await h.Service.CreateZoneAsync(h.BranchId, PolygonZone("Near", Square));
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.Failure!.HttpStatus);
    }

    [Fact]
    public async Task Concurrent_creates_respect_the_allowance()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, false, 2);
        // The advisory lock serializes concurrent creates on PostgreSQL
        // (per-request scopes); here the count check itself must cap the
        // total at the limit across repeated attempts.
        var successes = 0;
        for (var i = 0; i < 4; i++)
            if ((await h.Service.CreateZoneAsync(
                    h.BranchId, PolygonZone($"Zone {i}", Square))).IsSuccess)
                successes++;
        Assert.Equal(2, successes);
        Assert.Equal(2, (await h.Service.ListZonesAsync(h.BranchId)).Value!.Zones.Count);
    }
}

public sealed class DeliveryZonesReviewFixTests
{
    private static readonly GeoPointDto[] Square =
    {
        new(31.50m, 74.34m), new(31.50m, 74.38m), new(31.54m, 74.38m), new(31.54m, 74.34m)
    };

    [Fact]
    public async Task Fee_save_never_reactivates_or_deletes_an_inactive_legacy_zone()
    {
        using var h = new DeliveryHarness();
        var saved = await h.EnableAsync(150m, 5m); // legacy circle zone
        var legacy = Assert.Single(saved.Zones!);
        Assert.True((await h.Service.SetZoneActiveAsync(h.BranchId, legacy.Id, false)).IsSuccess);

        // The settings page echoes the (now empty) geometry on a fee save.
        var echo = (await h.Service.GetSettingsAsync(h.BranchId)).Value!;
        Assert.Null(echo.DeliveryRadiusKm); // inactive legacy publishes nothing
        var feeSave = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 200m, echo.DeliveryRadiusKm,
                echo.DeliveryAreaType, echo.DeliveryPolygon));
        Assert.True(feeSave.IsSuccess, feeSave.Failure?.Message);
        var zone = Assert.Single(feeSave.Value!.Zones!);
        Assert.False(zone.IsActive); // still off, not deleted, not revived
        var quote = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.52m, 74.36m);
        Assert.False(quote.IsAvailable); // none active fails closed
    }

    [Fact]
    public async Task Deleting_the_last_zone_does_not_resurrect_legacy_geometry()
    {
        using var h = new DeliveryHarness();
        var saved = await h.EnableAsync(150m, null, DeliveryAreaTypes.Polygon, Square);
        var legacy = Assert.Single(saved.Zones!);
        Assert.True((await h.Service.DeleteZoneAsync(h.BranchId, legacy.Id)).IsSuccess);
        var settings = (await h.Service.GetSettingsAsync(h.BranchId)).Value!;
        Assert.Empty(settings.Zones!);
        Assert.Null(settings.DeliveryPolygon);
        // E-04/OB-06: deleting the last area stops delivery (fail
        // closed), it never widens to address-only/unlimited — with
        // or without a pin inside the deleted polygon.
        foreach (var (lat, lng) in new (decimal?, decimal?)[] { (null, null), (31.52m, 74.36m) })
        {
            var quote = await h.Service.QuoteAsync(h.TenantId, h.BranchId, lat, lng);
            Assert.False(quote.IsAvailable);
            Assert.Equal("no_delivery_area", quote.ReasonCode);
            Assert.False(quote.PinRequired);
        }
    }

    [Fact]
    public async Task First_area_via_legacy_settings_counts_against_the_plan()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = DeliveryZoneLimitDto.NotConfigured;
        var denied = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, 5m, DeliveryAreaTypes.Radius, null));
        Assert.False(denied.IsSuccess);
        Assert.Equal("delivery.zone_limit_reached", denied.Failure!.Code);
        // Fee/enabled without geometry stays allowed.
        var feeOnly = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null, DeliveryAreaTypes.Radius, null));
        Assert.True(feeOnly.IsSuccess, feeOnly.Failure?.Message);
    }
}

/// <summary>Map-editor audit round: configurable circle radius cap
/// (Delivery:MaxZoneRadiusMeters, default 100 km) with grandfathering,
/// shape-consistency refusals, and the deterministic overlap rule.</summary>
public sealed class DeliveryZoneRadiusCapTests
{
    private static readonly GeoPointDto[] Square =
    {
        new(31.50m, 74.34m), new(31.50m, 74.38m), new(31.54m, 74.38m), new(31.54m, 74.34m)
    };

    private static CreateDeliveryZoneRequest Circle(string name, decimal? radiusKm)
        => new(name, DeliveryZoneShapeTypes.Circle, null, radiusKm);

    [Fact]
    public async Task Default_radius_cap_is_100_km_and_configurable()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        Assert.Equal(100_000, (await h.Service.ListZonesAsync(h.BranchId)).Value!.MaxZoneRadiusMeters);
        Assert.True((await h.Service.CreateZoneAsync(h.BranchId, Circle("At cap", 100m))).IsSuccess);
        var over = await h.Service.CreateZoneAsync(h.BranchId, Circle("Over cap", 100.01m));
        Assert.False(over.IsSuccess);
        Assert.Equal("delivery.validation", over.Failure!.Code);
        Assert.Contains("100", over.Failure.Message);

        // A tighter configured cap binds new circles (5,000 m = 5 km).
        using var tight = new DeliveryHarness(
            new CoreKit.Delivery.Services.DeliveryOptions { MaxZoneRadiusMeters = 5_000 });
        tight.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        Assert.True((await tight.Service.CreateZoneAsync(tight.BranchId, Circle("Near", 5m))).IsSuccess);
        Assert.False((await tight.Service.CreateZoneAsync(tight.BranchId, Circle("Far", 5.01m))).IsSuccess);
    }

    [Fact]
    public async Task Stored_over_cap_radius_is_grandfathered_not_grown()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        // Pre-cap stored circle (seeded as a legacy row would sit).
        var legacy = new CoreKit.Delivery.Domain.DeliveryZone
        {
            Id = Guid.NewGuid(), TenantId = h.TenantId, BranchId = h.BranchId,
            Name = "Old wide area", ShapeType = DeliveryZoneShapeTypes.Circle,
            RadiusKm = 500m, IsActive = false, CreatedAtUtc = DateTime.UtcNow
        };
        h.Db.Zones.Add(legacy);
        await h.Db.SaveChangesAsync();

        // Switch back on and rename at the same radius: allowed.
        Assert.True((await h.Service.SetZoneActiveAsync(h.BranchId, legacy.Id, true)).IsSuccess);
        var renamed = await h.Service.UpdateZoneAsync(h.BranchId, legacy.Id,
            new UpdateDeliveryZoneRequest("Old wide area renamed",
                DeliveryZoneShapeTypes.Circle, null, 500m));
        Assert.True(renamed.IsSuccess, renamed.Failure?.Message);
        // Grow past the stored size: refused. Shrink: allowed.
        Assert.False((await h.Service.UpdateZoneAsync(h.BranchId, legacy.Id,
            new UpdateDeliveryZoneRequest("Grown",
                DeliveryZoneShapeTypes.Circle, null, 500.01m))).IsSuccess);
        Assert.True((await h.Service.UpdateZoneAsync(h.BranchId, legacy.Id,
            new UpdateDeliveryZoneRequest("Shrunk",
                DeliveryZoneShapeTypes.Circle, null, 250m))).IsSuccess);
    }

    [Fact]
    public async Task Legacy_settings_radius_obeys_the_same_cap()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        var over = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, 101m, DeliveryAreaTypes.Radius, null));
        Assert.False(over.IsSuccess);
        Assert.Equal("delivery.validation", over.Failure!.Code);
        var atCap = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, 100m, DeliveryAreaTypes.Radius, null));
        Assert.True(atCap.IsSuccess, atCap.Failure?.Message);
    }

    [Fact]
    public async Task Legacy_grandfathering_uses_current_zone_not_frozen_settings_row()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        // Frozen settings row still carries the old 500 km radius; the
        // current legacy zone was already shrunk to 12 km. Growing via
        // the legacy settings path must grandfather against 12 km (and
        // the 100 km cap), never the frozen 500 km.
        h.Db.BranchSettings.Add(new CoreKit.Delivery.Domain.BranchDeliverySettings
        {
            Id = Guid.NewGuid(), TenantId = h.TenantId, BranchId = h.BranchId,
            Enabled = true, FeeAmount = 150m, RadiusKm = 500m,
            AreaType = DeliveryAreaTypes.Radius, CreatedAtUtc = DateTime.UtcNow
        });
        h.Db.Zones.Add(new CoreKit.Delivery.Domain.DeliveryZone
        {
            Id = Guid.NewGuid(), TenantId = h.TenantId, BranchId = h.BranchId,
            Name = "Old wide area", ShapeType = DeliveryZoneShapeTypes.Circle,
            RadiusKm = 12m, IsActive = true, IsLegacyOrigin = true,
            CreatedAtUtc = DateTime.UtcNow
        });
        await h.Db.SaveChangesAsync();

        var regrown = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, 200m, DeliveryAreaTypes.Radius, null));
        Assert.False(regrown.IsSuccess);
        Assert.Equal("delivery.validation", regrown.Failure!.Code);
        // Keeping the current size (echo) and shrinking stay allowed.
        Assert.True((await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, 12m, DeliveryAreaTypes.Radius, null))).IsSuccess);
        Assert.True((await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, 10m, DeliveryAreaTypes.Radius, null))).IsSuccess);
    }

    [Fact]
    public async Task Shape_consistency_is_enforced()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        // Polygon carrying a radius, circle carrying a ring, circle
        // with no radius, non-positive radius: all refused.
        Assert.False((await h.Service.CreateZoneAsync(h.BranchId,
            new CreateDeliveryZoneRequest("Mixed", DeliveryZoneShapeTypes.Polygon, Square, 5m))).IsSuccess);
        Assert.False((await h.Service.CreateZoneAsync(h.BranchId,
            new CreateDeliveryZoneRequest("Mixed", DeliveryZoneShapeTypes.Circle, Square, 5m))).IsSuccess);
        Assert.False((await h.Service.CreateZoneAsync(h.BranchId, Circle("No radius", null))).IsSuccess);
        Assert.False((await h.Service.CreateZoneAsync(h.BranchId, Circle("Zero", 0m))).IsSuccess);
        Assert.False((await h.Service.CreateZoneAsync(h.BranchId, Circle("Negative", -1m))).IsSuccess);
        // Circle on a branch with no pin: the centre is the branch pin,
        // so there is nothing to measure from — refused, never guessed.
        var pinless = Guid.NewGuid();
        h.Branches.Add(h.TenantId, pinless, lat: null, lng: null);
        Assert.False((await h.Service.CreateZoneAsync(pinless, Circle("Pinless", 5m))).IsSuccess);
    }

    [Fact]
    public async Task Overlapping_zones_match_oldest_first_and_fee_is_flat_once()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.ZoneLimit = new DeliveryZoneLimitDto(true, true, 0);
        await h.EnableAsync(150m);
        var first = (await h.Service.CreateZoneAsync(h.BranchId,
            new CreateDeliveryZoneRequest("First", DeliveryZoneShapeTypes.Polygon, Square))).Value!;
        h.Time.Now = h.Time.Now.AddMinutes(1);
        var second = (await h.Service.CreateZoneAsync(h.BranchId,
            new CreateDeliveryZoneRequest("Second", DeliveryZoneShapeTypes.Polygon, Square))).Value!;
        Assert.NotEqual(first.Id, second.Id);

        // Pin inside BOTH zones: oldest zone is the match, fee once.
        var quote = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.52m, 74.36m);
        Assert.True(quote.IsAvailable);
        Assert.Equal(first.Id, quote.MatchedZoneId);
        Assert.Equal(150m, quote.DeliveryFeeAmount);
    }
}
