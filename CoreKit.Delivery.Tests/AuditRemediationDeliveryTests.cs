using CoreKit.Delivery.Contracts;
using Xunit;

namespace CoreKit.Delivery.Tests;

/// <summary>Audit remediation 2026-12-12: D-05 polygon shape validation,
/// D-10 failed-delivery reason required.</summary>
public sealed class AuditRemediationDeliveryTests
{
    private static async Task<string?> PolygonError(GeoPointDto[] polygon)
    {
        using var h = new DeliveryHarness();
        var result = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null, "polygon", polygon));
        return result.IsSuccess ? null : result.Failure!.Message;
    }

    [Fact]
    public async Task Normal_and_closed_rings_still_save()
    {
        Assert.Null(await PolygonError(new[]
        {
            new GeoPointDto(31.50m, 74.34m), new GeoPointDto(31.50m, 74.38m),
            new GeoPointDto(31.54m, 74.38m), new GeoPointDto(31.54m, 74.34m)
        }));
        // Closed ring (first == last) is a legitimate spelling.
        Assert.Null(await PolygonError(new[]
        {
            new GeoPointDto(31.50m, 74.34m), new GeoPointDto(31.50m, 74.38m),
            new GeoPointDto(31.54m, 74.38m), new GeoPointDto(31.50m, 74.34m)
        }));
    }

    [Fact]
    public async Task Oversize_polygon_is_refused()
    {
        var ring = Enumerable.Range(0, 201)
            .Select(i => new GeoPointDto(31.5m + i * 0.0001m, 74.3m + (i % 7) * 0.001m))
            .ToArray();
        // Current cap is 100 corners (Delivery:MaxZonePolygonPoints
        // default; the former 200 was superseded by the zones round).
        // The ring also self-crosses: the cap must be reported first,
        // before the O(n^2) self-intersection check.
        Assert.Contains("at most 100", await PolygonError(ring));
    }

    [Fact]
    public async Task Bowtie_polygon_is_refused()
    {
        var error = await PolygonError(new[]
        {
            new GeoPointDto(31.50m, 74.34m), new GeoPointDto(31.55m, 74.39m),
            new GeoPointDto(31.50m, 74.38m), new GeoPointDto(31.54m, 74.34m)
        });
        Assert.Contains("cross over itself", error);
    }

    [Fact]
    public async Task Degenerate_and_duplicate_polygons_are_refused()
    {
        var collinear = await PolygonError(new[]
        {
            new GeoPointDto(31.50m, 74.34m), new GeoPointDto(31.51m, 74.35m),
            new GeoPointDto(31.52m, 74.36m)
        });
        Assert.Contains("straight line", collinear);

        var duplicate = await PolygonError(new[]
        {
            new GeoPointDto(31.50m, 74.34m), new GeoPointDto(31.50m, 74.34m),
            new GeoPointDto(31.54m, 74.38m), new GeoPointDto(31.54m, 74.34m)
        });
        Assert.Contains("twice in a row", duplicate);
    }

    [Fact]
    public async Task Delivery_failed_without_a_reason_is_refused()
    {
        using var h = new DeliveryHarness();
        var order = h.Orders.Add(h.TenantId, h.BranchId);
        await h.Service.EnsureJobAsync(h.TenantId, order.OrderId, h.BranchId);
        Assert.True((await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.Dispatched))).IsSuccess);

        var refused = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.DeliveryFailed));
        Assert.False(refused.IsSuccess);
        Assert.Equal("delivery.validation", refused.Failure!.Code);

        var blank = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.DeliveryFailed, "   "));
        Assert.False(blank.IsSuccess);

        var ok = await h.Service.TransitionAsync(order.OrderId,
            new DeliveryTransitionRequest(DeliveryStatus.DeliveryFailed, "Customer unavailable"));
        Assert.True(ok.IsSuccess, ok.Failure?.Code);
    }
}
