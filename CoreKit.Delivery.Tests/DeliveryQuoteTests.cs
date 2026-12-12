using CoreKit.Delivery.Contracts;
using Xunit;

namespace CoreKit.Delivery.Tests;

/// <summary>Serviceability/fee quote: exact former Orders placement
/// semantics (pin required only when an area is configured, broken config
/// fails closed, polygon boundary = inside, unrounded radius comparison).</summary>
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
    public async Task Address_only_branch_needs_no_pin()
    {
        using var h = new DeliveryHarness();
        await h.EnableAsync(150m);
        var quote = await h.Service.QuoteAsync(h.TenantId, h.BranchId, null, null);
        Assert.True(quote.IsAvailable);
        Assert.Equal("available", quote.ReasonCode);
        Assert.False(quote.PinRequired);
        Assert.Equal(150m, quote.DeliveryFeeAmount);
        Assert.Null(quote.DistanceKm);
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

        await h.EnableAsync(150m);
        var check = await h.Service.CheckAsync(h.BranchId, new DeliveryCheckRequest(null, null));
        Assert.True(check.IsSuccess, check.Failure?.Code);
        Assert.True(check.Value!.IsAvailable);

        var missing = await h.Service.CheckAsync(Guid.NewGuid(), new DeliveryCheckRequest(null, null));
        Assert.Equal("delivery.not_found", missing.Failure!.Code);

        h.Permissions.AllowAll = false;
        var denied = await h.Service.CheckAsync(h.BranchId, new DeliveryCheckRequest(null, null));
        Assert.Equal("delivery.forbidden", denied.Failure!.Code);
    }
}
