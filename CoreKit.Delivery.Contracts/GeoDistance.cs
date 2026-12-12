namespace CoreKit.Delivery.Contracts;

/// <summary>
/// The pure great-circle distance helper (D-120, F4): the Haversine helper the
/// ST-05 assessment recorded as Store's unbuilt remainder ("only the Haversine
/// helper (no consumer) … remain") — built now that delivery service-area
/// validation is its first consumer. It lives in <c>CoreKit.Delivery.Contracts</c>
/// following the <see cref="BranchHoursEvaluator"/> precedent (pure shared logic
/// in Contracts, consumable without an implementation reference; Orders already
/// references Delivery.Contracts).
///
/// Rules:
///  - Earth radius 6371.0088 km (the IUGG mean radius).
///  - Inputs are decimal degrees, converted to double ONLY inside this helper:
///    distance is not money, so no double ever enters a money path (D-100 is
///    untouched — this function feeds a radius comparison and an audit
///    snapshot, never a total).
///  - The function is total and side-effect-free: identical points answer 0,
///    antipodal points answer half the Earth's circumference, and the
///    haversine term is clamped to [0, 1] so floating-point overshoot near
///    the antipodes can never push <see cref="Math.Asin"/> out of domain.
///    Callers validate coordinate ranges at their own boundary (the Store
///    branch-marker rules / the Orders placement validation); this helper
///    deliberately does not re-litigate them.
/// </summary>
public static class GeoDistance
{
    private const double EarthRadiusKm = 6371.0088;

    /// <summary>The great-circle distance in kilometres between two points
    /// given as (latitude, longitude) in decimal degrees.</summary>
    public static double DistanceKm(decimal lat1, decimal lon1, decimal lat2, decimal lon2)
    {
        var phi1 = ToRadians((double)lat1);
        var phi2 = ToRadians((double)lat2);
        var deltaPhi = ToRadians((double)lat2 - (double)lat1);
        var deltaLambda = ToRadians((double)lon2 - (double)lon1);

        var sinHalfPhi = Math.Sin(deltaPhi / 2d);
        var sinHalfLambda = Math.Sin(deltaLambda / 2d);
        var a = sinHalfPhi * sinHalfPhi
            + Math.Cos(phi1) * Math.Cos(phi2) * sinHalfLambda * sinHalfLambda;
        // Clamp against floating-point overshoot (a hair over 1 near the
        // antipodes would make Asin return NaN).
        a = Math.Clamp(a, 0d, 1d);
        return 2d * EarthRadiusKm * Math.Asin(Math.Sqrt(a));
    }

    private static double ToRadians(double degrees) => degrees * Math.PI / 180d;
}
