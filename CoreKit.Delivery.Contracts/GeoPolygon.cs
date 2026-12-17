using System.Text.Json;
using System.Text.Json.Serialization;

namespace CoreKit.Delivery.Contracts;

/// <summary>
/// One point of a delivery-area polygon (completion program, A6): a
/// (latitude, longitude) pair in decimal degrees. On the wire it is a
/// JSON array of exactly two numbers — [lat, lng] — never an object:
/// the polygon contract is an array of pairs (the Leaflet/OSM drawing
/// shape the storefront produces), and the converter below pins that
/// shape in both directions so no client or stored JSON can drift into
/// an object form. Range validity (lat ∈ [-90, 90], lng ∈ [-180, 180])
/// is enforced at the write boundary (the delivery-settings operation),
/// not here — this record is a pure value.
/// </summary>
[JsonConverter(typeof(GeoPointDtoJsonConverter))]
public sealed record GeoPointDto(decimal Latitude, decimal Longitude);

/// <summary>The [lat, lng] pair converter for <see cref="GeoPointDto"/>:
/// writes a two-element JSON array; reads exactly that (anything else is
/// a JsonException, which the settings operation surfaces as a canonical
/// validation failure at its own boundary — a malformed polygon can
/// never be stored).</summary>
public sealed class GeoPointDtoJsonConverter : JsonConverter<GeoPointDto>
{
    public override GeoPointDto Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("A polygon point must be a [latitude, longitude] array.");
        if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetDecimal(out var latitude))
            throw new JsonException("A polygon point's latitude must be a number.");
        if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetDecimal(out var longitude))
            throw new JsonException("A polygon point's longitude must be a number.");
        if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray)
            throw new JsonException("A polygon point must have exactly two numbers.");
        return new GeoPointDto(latitude, longitude);
    }

    public override void Write(Utf8JsonWriter writer, GeoPointDto value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(value.Latitude);
        writer.WriteNumberValue(value.Longitude);
        writer.WriteEndArray();
    }
}

/// <summary>
/// Point-in-polygon for delivery service areas (completion program, A6),
/// beside <see cref="GeoDistance"/> in Contracts on the same precedent:
/// pure shared geometry, consumable without an implementation reference
/// (Orders already references Delivery.Contracts).
///
/// Algorithm: even-odd ray casting over the ring treated as CLOSED (the
/// last point connects back to the first; a repeated first point at the
/// end is harmless), preceded by an explicit on-segment pass — a point
/// exactly ON an edge or a vertex counts as INSIDE. That boundary rule
/// is deliberate: a customer whose pin lands on the drawn boundary is
/// served, and the rule keeps the verdict deterministic instead of
/// leaving edge points to floating-point luck. Coordinates convert to
/// double ONLY inside this helper (planar approximation over a
/// neighbourhood-scale polygon — at delivery-area sizes the distortion
/// is orders of magnitude below GPS accuracy; distance itself is never
/// computed here, so D-100 money discipline is untouched). A ring with
/// fewer than 3 points contains nothing (the write boundary rejects
/// such rings; this is the fail-closed read posture).
/// </summary>
public static class GeoPolygon
{
    // ~0.1 mm in degrees: tight enough that only a genuinely collinear
    // point reads as on-edge, loose enough to absorb decimal→double
    // conversion noise on values the client drew.
    private const double BoundaryEpsilon = 1e-9;

    public static bool Contains(IReadOnlyList<GeoPointDto>? polygon, decimal latitude, decimal longitude)
    {
        if (polygon is null || polygon.Count < 3) return false;
        var x = (double)longitude;
        var y = (double)latitude;
        var inside = false;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            var ax = (double)a.Longitude; var ay = (double)a.Latitude;
            var bx = (double)b.Longitude; var by = (double)b.Latitude;

            if (IsOnSegment(x, y, ax, ay, bx, by)) return true;

            // Ray cast toward +x: toggle when the edge straddles the
            // horizontal line through the point and the crossing lies
            // to the point's right.
            if ((ay > y) != (by > y))
            {
                var crossingX = ax + (y - ay) * (bx - ax) / (by - ay);
                if (x < crossingX) inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>Shortest distance in metres from a point to the ring
    /// (the polygon boundary), for accuracy-aware containment checks
    /// (dine-in verification): a point inside whose distance to the
    /// ring exceeds the GPS accuracy radius is certainly inside, and
    /// symmetrically outside; anything closer is uncertain. Computed
    /// in a local equirectangular projection centred on the point
    /// (x scaled by cos(latitude)) — at building/neighbourhood scale
    /// the distortion is far below GPS accuracy. A ring with fewer
    /// than 3 points has no boundary: positive infinity (callers
    /// treat the verdict as uncertain / fail closed).</summary>
    public static double DistanceToRingMeters(
        IReadOnlyList<GeoPointDto>? polygon, decimal latitude, decimal longitude)
    {
        if (polygon is null || polygon.Count < 3) return double.PositiveInfinity;
        var ring = polygon.Count > 3 && polygon[0] == polygon[^1]
            ? polygon.Take(polygon.Count - 1).ToArray()
            : polygon.ToArray();
        if (ring.Length < 3) return double.PositiveInfinity;
        const double earthRadiusMeters = 6371008.8;
        var lat0 = (double)latitude * Math.PI / 180d;
        var cosLat = Math.Cos(lat0);
        (double X, double Y) Project(GeoPointDto point) => (
            earthRadiusMeters * cosLat * ((double)point.Longitude - (double)longitude) * Math.PI / 180d,
            earthRadiusMeters * ((double)point.Latitude - (double)latitude) * Math.PI / 180d);
        var best = double.PositiveInfinity;
        for (var i = 0; i < ring.Length; i++)
        {
            var a = Project(ring[i]);
            var b = Project(ring[(i + 1) % ring.Length]);
            best = Math.Min(best, PointToSegmentMeters(a, b));
        }
        return best;
    }

    /// <summary>Distance from the origin (the projected query point)
    /// to segment a-b, clamped to the segment's endpoints.</summary>
    private static double PointToSegmentMeters((double X, double Y) a, (double X, double Y) b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lengthSquared = dx * dx + dy * dy;
        var t = lengthSquared == 0d ? 0d
            : Math.Clamp(-(a.X * dx + a.Y * dy) / lengthSquared, 0d, 1d);
        var px = a.X + t * dx;
        var py = a.Y + t * dy;
        return Math.Sqrt(px * px + py * py);
    }

    /// <summary>Shared ring validation (delivery zones + store boundary):
    /// at least 3 distinct points, at most maxDistinctPoints distinct
    /// corners (a stored ring over the cap is grandfathered — it may be
    /// saved unchanged or shrunk, never grown past its stored size),
    /// in-range coordinates, no repeated neighbouring point, real area,
    /// no self-intersection. Returns a plain-words problem or null.</summary>
    public static string? Validate(IReadOnlyList<GeoPointDto>? polygon,
        int maxDistinctPoints = 100, int grandfatheredDistinct = 0)
    {
        if (polygon is null) return "A delivery polygon is required.";
        if (polygon.Count < 3) return "A delivery polygon must have at least three points.";
        // ORDER IS LOAD-BEARING: the count cap is judged before every
        // shape check below, in particular the O(n^2) self-intersection
        // scan — an oversize ring is refused for its size, cheaply,
        // whatever else is wrong with it. Callers must pass the STORED
        // ring's size as grandfatheredDistinct, never the supplied
        // ring's own (that would grandfather any size past the cap).
        // Hard ceiling regardless of cap/grandfathering (config clamps at
        // 500, the former cap was 200): bounds the O(n^2) self-intersection
        // check even when a validator passes the ring's own size as the
        // grandfathered count.
        if (polygon.Count > 501)
            return $"A delivery area can have at most {maxDistinctPoints} corners. Please draw it again with fewer corners.";
        var distinctCap = Math.Max(maxDistinctPoints, grandfatheredDistinct);
        if (polygon.Distinct().Count() > distinctCap || polygon.Count > distinctCap + 1)
            return $"A delivery area can have at most {maxDistinctPoints} corners. Please draw it again with fewer corners.";
        foreach (var point in polygon)
        {
            if (point.Latitude is < -90m or > 90m)
                return "Every delivery polygon latitude must be between -90 and 90.";
            if (point.Longitude is < -180m or > 180m)
                return "Every delivery polygon longitude must be between -180 and 180.";
        }
        var ring = polygon.Count > 3 && polygon[0] == polygon[^1]
            ? polygon.Take(polygon.Count - 1).ToArray()
            : polygon.ToArray();
        if (ring.Distinct().Count() < 3)
            return "A delivery polygon must have at least three different points.";
        for (var i = 0; i < ring.Length; i++)
            if (ring[i] == ring[(i + 1) % ring.Length])
                return "A delivery polygon must not repeat the same point twice in a row.";
        decimal twiceArea = 0;
        for (var i = 0; i < ring.Length; i++)
        {
            var a = ring[i];
            var b = ring[(i + 1) % ring.Length];
            twiceArea += a.Longitude * b.Latitude - b.Longitude * a.Latitude;
        }
        if (twiceArea == 0m)
            return "A delivery polygon must enclose an area; its points must not lie in a straight line.";
        for (var i = 0; i < ring.Length; i++)
        {
            var a1 = ring[i];
            var a2 = ring[(i + 1) % ring.Length];
            for (var j = i + 1; j < ring.Length; j++)
            {
                if (j == i + 1 || (i == 0 && j == ring.Length - 1)) continue;
                var b1 = ring[j];
                var b2 = ring[(j + 1) % ring.Length];
                if (SegmentsIntersect(a1, a2, b1, b2))
                    return "A delivery polygon must not cross over itself.";
            }
        }
        return null;
    }

    private static decimal Cross(GeoPointDto o, GeoPointDto a, GeoPointDto b)
        => (a.Longitude - o.Longitude) * (b.Latitude - o.Latitude)
           - (a.Latitude - o.Latitude) * (b.Longitude - o.Longitude);

    private static bool OnSegment(GeoPointDto p, GeoPointDto a, GeoPointDto b)
        => Math.Min(a.Longitude, b.Longitude) <= p.Longitude && p.Longitude <= Math.Max(a.Longitude, b.Longitude)
           && Math.Min(a.Latitude, b.Latitude) <= p.Latitude && p.Latitude <= Math.Max(a.Latitude, b.Latitude);

    private static bool SegmentsIntersect(GeoPointDto p1, GeoPointDto p2, GeoPointDto p3, GeoPointDto p4)
    {
        var d1 = Cross(p3, p4, p1);
        var d2 = Cross(p3, p4, p2);
        var d3 = Cross(p1, p2, p3);
        var d4 = Cross(p1, p2, p4);
        if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0))
            && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0)))
            return true;
        return d1 == 0 && OnSegment(p1, p3, p4)
            || d2 == 0 && OnSegment(p2, p3, p4)
            || d3 == 0 && OnSegment(p3, p1, p2)
            || d4 == 0 && OnSegment(p4, p1, p2);
    }

    private static bool IsOnSegment(double px, double py, double ax, double ay, double bx, double by)
    {
        var cross = (px - ax) * (by - ay) - (py - ay) * (bx - ax);
        if (Math.Abs(cross) > BoundaryEpsilon) return false;
        // Collinear: inside the edge's bounding box (with the same
        // epsilon) means on the segment, vertices included.
        return px >= Math.Min(ax, bx) - BoundaryEpsilon && px <= Math.Max(ax, bx) + BoundaryEpsilon
            && py >= Math.Min(ay, by) - BoundaryEpsilon && py <= Math.Max(ay, by) + BoundaryEpsilon;
    }
}
