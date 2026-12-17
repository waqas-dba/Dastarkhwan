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

    // ------------------------------------------------- DistanceToRingMeters

    [Fact]
    public void Distance_to_ring_at_centre_is_half_the_square_width()
    {
        // The ring is square in DEGREES (0.04 x 0.04), not metres: at
        // latitude 31.52 a degree of longitude is cos(31.52) ~ 0.853 of
        // a degree of latitude, so the east/west edges are the nearest
        // ring — 0.02 deg lng ~ 1,896 m, vs ~2,224 m to north/south.
        var distance = GeoPolygon.DistanceToRingMeters(Square, 31.52m, 74.36m);
        Assert.InRange(distance, 1850d, 1950d);
    }

    [Fact]
    public void Distance_to_ring_east_outside_scales_longitude_by_cos_latitude()
    {
        // 0.01 degrees of longitude east of the square at centre
        // latitude: ~948 m (cos-scaled), materially less than the
        // ~1,112 m the same 0.01 degrees of latitude measures north.
        var east = GeoPolygon.DistanceToRingMeters(Square, 31.52m, 74.39m);
        Assert.InRange(east, 900d, 1000d);
        var north = GeoPolygon.DistanceToRingMeters(Square, 31.55m, 74.36m);
        Assert.True(east < north - 100d);
    }

    [Fact]
    public void Distance_to_ring_on_an_edge_or_vertex_is_zero()
    {
        Assert.InRange(GeoPolygon.DistanceToRingMeters(Square, 31.50m, 74.36m), 0d, 0.01d);
        Assert.InRange(GeoPolygon.DistanceToRingMeters(Square, 31.54m, 74.38m), 0d, 0.01d);
    }

    [Fact]
    public void Distance_to_ring_outside_measures_to_the_nearest_edge()
    {
        // 0.01 degrees of latitude north of the square: ~1,112 m.
        var distance = GeoPolygon.DistanceToRingMeters(Square, 31.55m, 74.36m);
        Assert.InRange(distance, 1050d, 1180d);
        // Diagonally outside a corner measures to the corner itself.
        var corner = GeoPolygon.DistanceToRingMeters(Square, 31.55m, 74.39m);
        Assert.True(corner > distance);
    }

    [Fact]
    public void Distance_to_ring_ignores_a_repeated_closing_point()
    {
        var closed = Square.Concat(new[] { Square[0] }).ToArray();
        Assert.Equal(
            GeoPolygon.DistanceToRingMeters(Square, 31.52m, 74.36m),
            GeoPolygon.DistanceToRingMeters(closed, 31.52m, 74.36m), precision: 6);
    }

    [Fact]
    public void Distance_to_ring_without_a_ring_is_infinite()
    {
        Assert.Equal(double.PositiveInfinity,
            GeoPolygon.DistanceToRingMeters(null, 31.52m, 74.36m));
        Assert.Equal(double.PositiveInfinity,
            GeoPolygon.DistanceToRingMeters(
                new[] { new GeoPointDto(31.5m, 74.3m), new GeoPointDto(31.5m, 74.4m) },
                31.52m, 74.36m));
    }

}
