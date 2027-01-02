using System.Text.Json;
using CoreKit.Delivery.Contracts;
using CoreKit.Delivery.Services;
using Xunit;

namespace CoreKit.Delivery.Tests;

/// <summary>Serviceability/fee quote: pin required when an area is
/// configured, broken config fails closed, polygon boundary = inside,
/// unrounded radius comparison — and OB-06: no area defined at all
/// fails closed (no_delivery_area), never silently unlimited.</summary>
public sealed class DeliveryQuoteTests
{
    private static readonly GeoPointDto[] Square =
    {
        new(31.50m, 74.34m), new(31.50m, 74.38m), new(31.54m, 74.38m), new(31.54m, 74.34m)
    };

    [Fact]
    public async Task Disabled_and_unentitled_verdicts()
    {
        using var h = new DeliveryHarness();
        var disabled = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.52m, 74.36m);
        Assert.False(disabled.IsAvailable);
        Assert.Equal("delivery_disabled", disabled.ReasonCode);

        await h.EnableAsync(150m);
        h.Entitlement.Entitled = false;
        var unentitled = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.52m, 74.36m);
        Assert.False(unentitled.IsAvailable);
        Assert.Equal("delivery_not_entitled", unentitled.ReasonCode);
        Assert.Equal(150m, unentitled.DeliveryFeeAmount);
    }

    [Fact]
    public async Task No_area_configured_fails_closed_never_address_only()
    {
        // E-04: delivery on with no zone and no legacy geometry is not
        // unlimited address-only delivery — with or without a pin.
        using var h = new DeliveryHarness();
        await h.EnableAsync(150m);
        foreach (var (lat, lng) in new (decimal?, decimal?)[] { (null, null), (31.52m, 74.36m) })
        {
            var quote = await h.Service.QuoteAsync(h.TenantId, h.BranchId, lat, lng);
            Assert.False(quote.IsAvailable);
            Assert.Equal("no_delivery_area", quote.ReasonCode);
            Assert.False(quote.PinRequired);
        }
        // OB-06 leg: the flat fee still rides the verdict; no pin, no distance.
        var noPin = await h.Service.QuoteAsync(h.TenantId, h.BranchId, null, null);
        Assert.Equal(150m, noPin.DeliveryFeeAmount);
        Assert.Null(noPin.DistanceKm);
    }

    [Fact]
    public async Task Cash_on_delivery_off_makes_delivery_ineligible()
    {
        // E-03: COD is the only delivery payment; off = named verdict
        // in the quote, even inside a configured area.
        using var h = new DeliveryHarness();
        var branchId = Guid.NewGuid();
        h.Branches.Add(h.TenantId, branchId, cashOnDeliveryEnabled: false);
        var saved = await h.Service.UpdateSettingsAsync(branchId,
            new UpdateDeliverySettingsRequest(true, 150m, 5m));
        Assert.True(saved.IsSuccess, saved.Failure?.Code);
        var quote = await h.Service.QuoteAsync(h.TenantId, branchId, 31.52m, 74.36m);
        Assert.False(quote.IsAvailable);
        Assert.Equal("cash_on_delivery_off", quote.ReasonCode);
        Assert.True(quote.PinRequired); // an active area exists
    }

    [Fact]
    public async Task Delivery_paused_quote_names_the_pause()
    {
        // Delivery-channel pause (2027-01-02): quote verdict matches
        // placement — its own plain reason, pickup named as available.
        using var h = new DeliveryHarness();
        var branchId = Guid.NewGuid();
        h.Branches.Add(h.TenantId, branchId, deliveryPaused: true);
        var saved = await h.Service.UpdateSettingsAsync(branchId,
            new UpdateDeliverySettingsRequest(true, 150m, 5m));
        Assert.True(saved.IsSuccess, saved.Failure?.Code);
        var quote = await h.Service.QuoteAsync(h.TenantId, branchId, 31.52m, 74.36m);
        Assert.False(quote.IsAvailable);
        Assert.Equal("delivery_paused", quote.ReasonCode);
        Assert.Equal("Delivery is paused at this branch. Pickup is available.", quote.Message);
        Assert.True(quote.PinRequired);
    }

    [Fact]
    public async Task Malformed_legacy_polygon_fails_closed_never_stale_radius()
    {
        // A legacy row in polygon mode whose ring is malformed (< 3
        // points, or missing) is NO area — the stale radius preserved
        // from before the mode switch must not revive delivery, even
        // for a pin well inside that radius, and no pin is required
        // for an area that cannot accept one.
        using var h = new DeliveryHarness();
        var nullRingBranch = Guid.NewGuid();
        h.Branches.Add(h.TenantId, nullRingBranch);
        h.Db.BranchSettings.Add(new CoreKit.Delivery.Domain.BranchDeliverySettings
        {
            Id = Guid.NewGuid(), TenantId = h.TenantId, BranchId = h.BranchId,
            Enabled = true, FeeAmount = 150m, RadiusKm = 5m,
            AreaType = DeliveryAreaTypes.Polygon,
            PolygonJson = "[[31.50,74.34],[31.54,74.38]]",
            CreatedAtUtc = DateTime.UtcNow
        });
        h.Db.BranchSettings.Add(new CoreKit.Delivery.Domain.BranchDeliverySettings
        {
            Id = Guid.NewGuid(), TenantId = h.TenantId, BranchId = nullRingBranch,
            Enabled = true, FeeAmount = 150m, RadiusKm = 5m,
            AreaType = DeliveryAreaTypes.Polygon, PolygonJson = null,
            CreatedAtUtc = DateTime.UtcNow
        });
        await h.Db.SaveChangesAsync();

        foreach (var branchId in new[] { h.BranchId, nullRingBranch })
        foreach (var (lat, lng) in new (decimal?, decimal?)[] { (null, null), (31.52m, 74.36m) })
        {
            var quote = await h.Service.QuoteAsync(h.TenantId, branchId, lat, lng);
            Assert.False(quote.IsAvailable);
            Assert.Equal("no_delivery_area", quote.ReasonCode);
            Assert.False(quote.PinRequired);
        }
    }

    [Fact]
    public async Task All_zones_off_fails_closed_with_plain_reason()
    {
        using var h = new DeliveryHarness();
        await h.EnableAsync(150m, 5m);
        var zone = Assert.Single((await h.Service.ListZonesAsync(h.BranchId)).Value!.Zones);
        Assert.True((await h.Service.SetZoneActiveAsync(h.BranchId, zone.Id, false)).IsSuccess);
        var quote = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.52m, 74.36m);
        Assert.False(quote.IsAvailable);
        Assert.Equal("no_delivery_area", quote.ReasonCode);
        Assert.False(quote.PinRequired);
    }

    [Fact]
    public void Polygon_wire_shape_is_lat_lng_pairs_both_directions()
    {
        // E-05: one wire shape — [lat, lng] tuples, never objects —
        // for zone/settings polygons (GeoPointDto's converter).
        var zone = new DeliveryZoneDto(Guid.NewGuid(), Guid.NewGuid(), "Main",
            DeliveryZoneShapeTypes.Polygon, Square, null, true, false,
            Guid.NewGuid(), DateTime.UtcNow, null);
        var json = JsonSerializer.Serialize(zone,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.Contains("\"polygon\":[[31.50,74.34]", json);
        var request = JsonSerializer.Deserialize<CreateDeliveryZoneRequest>(
            "{\"name\":\"Main\",\"shapeType\":\"polygon\",\"polygon\":[[31.5,74.34],[31.5,74.38],[31.54,74.38]]}",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.Equal(3, request!.Polygon!.Count);
        Assert.Equal(31.5m, request.Polygon[0].Latitude);
    }

    [Fact]
    public async Task Vertex_cap_cannot_be_configured_past_100()
    {
        using var h = new DeliveryHarness(new DeliveryOptions { MaxZonePolygonPoints = 500 });
        var list = await h.Service.ListZonesAsync(h.BranchId);
        Assert.Equal(100, list.Value!.MaxPolygonPoints);
    }

    [Fact]
    public async Task Radius_requires_pin_and_compares_distance()
    {
        using var h = new DeliveryHarness();
        await h.EnableAsync(150m, 5m);
        var noPin = await h.Service.QuoteAsync(h.TenantId, h.BranchId, null, null);
        Assert.Equal("pin_required", noPin.ReasonCode);
        Assert.True(noPin.PinRequired);

        // ~1.9 km from the branch marker (31.5204, 74.3587).
        var inside = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.5374m, 74.3587m);
        Assert.True(inside.IsAvailable, inside.ReasonCode);
        Assert.NotNull(inside.DistanceKm);

        // Karachi: far outside.
        var outside = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 24.8607m, 67.0011m);
        Assert.False(outside.IsAvailable);
        Assert.Equal("out_of_area", outside.ReasonCode);
    }

    [Fact]
    public async Task Radius_without_branch_marker_fails_closed()
    {
        using var h = new DeliveryHarness();
        var branchId = Guid.NewGuid();
        h.Branches.Add(h.TenantId, branchId, lat: null, lng: null);
        var saved = await h.Service.UpdateSettingsAsync(branchId,
            new UpdateDeliverySettingsRequest(true, 150m, 5m));
        Assert.True(saved.IsSuccess, saved.Failure?.Code);
        var quote = await h.Service.QuoteAsync(h.TenantId, branchId, 31.52m, 74.36m);
        Assert.False(quote.IsAvailable);
        Assert.Equal("out_of_area", quote.ReasonCode);
    }

    [Fact]
    public async Task Polygon_inside_boundary_outside_and_pin_required()
    {
        using var h = new DeliveryHarness();
        await h.EnableAsync(150m, null, "polygon", Square);

        var noPin = await h.Service.QuoteAsync(h.TenantId, h.BranchId, null, null);
        Assert.Equal("pin_required", noPin.ReasonCode);
        Assert.True(noPin.PinRequired);

        var inside = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.52m, 74.36m);
        Assert.True(inside.IsAvailable, inside.ReasonCode);

        var boundary = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.50m, 74.36m);
        Assert.True(boundary.IsAvailable, boundary.ReasonCode);

        var outside = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.60m, 74.36m);
        Assert.Equal("out_of_area", outside.ReasonCode);
    }

    [Fact]
    public async Task Missing_branch_verdict_and_staff_check_wrapper()
    {
        using var h = new DeliveryHarness();
        var quote = await h.Service.QuoteAsync(h.TenantId, Guid.NewGuid(), 31.52m, 74.36m);
        Assert.Equal("branch_not_found", quote.ReasonCode);

        await h.EnableAsync(150m, 5m);
        var check = await h.Service.CheckAsync(h.BranchId, new DeliveryCheckRequest(31.52m, 74.36m));
        Assert.True(check.IsSuccess, check.Failure?.Code);
        Assert.True(check.Value!.IsAvailable);

        var missing = await h.Service.CheckAsync(Guid.NewGuid(), new DeliveryCheckRequest(null, null));
        Assert.Equal("delivery.not_found", missing.Failure!.Code);

        h.Permissions.AllowAll = false;
        var denied = await h.Service.CheckAsync(h.BranchId, new DeliveryCheckRequest(null, null));
        Assert.Equal("delivery.forbidden", denied.Failure!.Code);
    }
}
