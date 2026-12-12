using CoreKit.Delivery.Contracts;
using Xunit;

namespace CoreKit.Delivery.Tests;

/// <summary>Pure point-in-polygon verdicts (moved from Store.Tests with the
/// Delivery extraction): inside/outside/on-edge/on-vertex, ring closed.</summary>
public sealed class GeoPolygonTests
{
    private static readonly GeoPointDto[] Square =
    {
        new(31.50m, 74.34m), new(31.50m, 74.38m), new(31.54m, 74.38m), new(31.54m, 74.34m)
    };

    // ------------------------------------------------------------ GeoPolygon

    [Fact]
    public void A_point_inside_the_square_is_inside()
        => Assert.True(GeoPolygon.Contains(Square, 31.52m, 74.36m));

    [Fact]
    public void A_point_outside_the_square_is_outside()
    {
        Assert.False(GeoPolygon.Contains(Square, 31.60m, 74.36m)); // north
        Assert.False(GeoPolygon.Contains(Square, 31.52m, 74.30m)); // west
        Assert.False(GeoPolygon.Contains(Square, 24.86m, 67.00m)); // Karachi
    }

    [Fact]
    public void A_point_on_an_edge_or_a_vertex_counts_as_inside()
    {
        Assert.True(GeoPolygon.Contains(Square, 31.50m, 74.36m)); // on the south edge
        Assert.True(GeoPolygon.Contains(Square, 31.52m, 74.38m)); // on the east edge
        Assert.True(GeoPolygon.Contains(Square, 31.54m, 74.38m)); // a vertex
    }

    [Fact]
    public void The_ring_is_treated_as_closed_without_a_repeated_first_point()
    {
        // The west edge exists only via the closing segment (last → first).
        Assert.True(GeoPolygon.Contains(Square, 31.52m, 74.34m));
        Assert.False(GeoPolygon.Contains(Square, 31.52m, 74.339m));
    }

    [Fact]
    public void A_ring_with_fewer_than_three_points_contains_nothing()
    {
        Assert.False(GeoPolygon.Contains(null, 31.52m, 74.36m));
        Assert.False(GeoPolygon.Contains(Array.Empty<GeoPointDto>(), 31.52m, 74.36m));
        Assert.False(GeoPolygon.Contains(new[] { new GeoPointDto(31.5m, 74.3m), new GeoPointDto(31.5m, 74.4m) },
            31.5m, 74.35m));
    }

    [Fact]
    public void A_concave_ring_excludes_its_notch()
    {
        // An L: the full square minus its north-east quadrant.
        var ell = new GeoPointDto[]
        {
            new(31.50m, 74.34m), new(31.50m, 74.38m), new(31.52m, 74.38m),
            new(31.52m, 74.36m), new(31.54m, 74.36m), new(31.54m, 74.34m)
        };
        Assert.True(GeoPolygon.Contains(ell, 31.51m, 74.37m));  // south-east arm
        Assert.True(GeoPolygon.Contains(ell, 31.53m, 74.35m));  // north-west arm
        Assert.False(GeoPolygon.Contains(ell, 31.53m, 74.37m)); // the notch
    }

}
