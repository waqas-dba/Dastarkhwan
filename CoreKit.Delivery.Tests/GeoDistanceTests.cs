using CoreKit.Delivery.Contracts;
using Xunit;

namespace CoreKit.Delivery.Tests;

/// <summary>
/// The Haversine helper (D-120, F4): pure-function coverage over known
/// geography — a published city-pair distance within tolerance, the
/// degenerate same-point case, and the antipodal sanity bound (half the
/// Earth's circumference for R = 6371.0088 km). Reference distances were
/// computed independently of the implementation (same formula, separate
/// tooling) and are asserted with a tolerance that absorbs rounding in the
/// published coordinates, never an exact bit match.
/// COMPILE-VERIFIED ONLY — first executed verdict is CI.
/// </summary>
public sealed class GeoDistanceTests
{
    // Lahore (31.5204, 74.3587) and Karachi (24.8607, 67.0011): the
    // reference great-circle distance is ≈ 1033.0 km.
    [Fact]
    public void Lahore_to_Karachi_matches_the_known_distance()
    {
        var distance = GeoDistance.DistanceKm(31.5204m, 74.3587m, 24.8607m, 67.0011m);
        Assert.InRange(distance, 1028d, 1038d);
    }

    // Islamabad (33.7294, 73.0931) to Lahore: ≈ 272.7 km — a second,
    // shorter pair, so the tolerance is not doing all the work at one scale.
    [Fact]
    public void Islamabad_to_Lahore_matches_the_known_distance()
    {
        var distance = GeoDistance.DistanceKm(33.7294m, 73.0931m, 31.5204m, 74.3587m);
        Assert.InRange(distance, 268d, 278d);
    }

    [Fact]
    public void The_same_point_is_zero_distance()
    {
        Assert.Equal(0d, GeoDistance.DistanceKm(31.5204m, 74.3587m, 31.5204m, 74.3587m));
    }

    [Fact]
    public void Distance_is_symmetric()
    {
        var outDistance = GeoDistance.DistanceKm(31.5204m, 74.3587m, 24.8607m, 67.0011m);
        var backDistance = GeoDistance.DistanceKm(24.8607m, 67.0011m, 31.5204m, 74.3587m);
        Assert.Equal(outDistance, backDistance, precision: 9);
    }

    [Fact]
    public void Antipodal_points_are_half_the_earths_circumference()
    {
        // (0, 0) and (0, 180) are exact antipodes: π × 6371.0088 ≈ 20015.1 km,
        // and the clamp keeps Asin in domain (no NaN).
        var distance = GeoDistance.DistanceKm(0m, 0m, 0m, 180m);
        Assert.InRange(distance, 20010d, 20020d);
    }

    [Fact]
    public void One_degree_of_longitude_on_the_equator_is_about_111_km()
    {
        var distance = GeoDistance.DistanceKm(0m, 0m, 0m, 1m);
        Assert.InRange(distance, 110.5d, 112d);
    }
}
