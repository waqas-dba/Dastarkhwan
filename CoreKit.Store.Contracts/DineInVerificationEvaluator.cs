using CoreKit.Delivery.Contracts;

namespace CoreKit.Store.Contracts;

/// <summary>The placement verdict for one QR dine-in order: allowed
/// or refused (with the distinct orders.* failure code), the outcome
/// to snapshot on the order, and the rounded accuracy to snapshot
/// (null when no usable fix was evaluated). Raw guest coordinates
/// never travel past this evaluation.</summary>
public sealed record DineInVerificationVerdict(
    bool Allowed, string Outcome, string? FailureCode, int? AccuracyMeters);

/// <summary>
/// Pure dine-in location verification (table ordering, 2026-12-16),
/// beside BranchHoursEvaluator in Contracts on the same precedent:
/// shared logic consumable without an implementation reference
/// (Orders evaluates; Store owns the configuration).
///
/// Accuracy semantics — a fix is a circle of radius = accuracy
/// around the reported point, never a point:
///  - radius area, d = haversine(centre, fix): certainly inside iff
///    d + a &lt;= r; certainly outside iff d - a &gt; r; else uncertain.
///  - polygon area: inside and distance-to-ring &gt; a = certainly
///    inside; outside and distance-to-ring &gt; a = certainly
///    outside; else uncertain (the circle straddles the boundary).
/// Policies: qr_only (or a disabled area) ignores location entirely.
/// check refuses only a certainly-outside fix; uncertain, denied,
/// unavailable and worse-than-MaxAccuracyMeters fixes order with
/// the outcome recorded for staff. strict allows only certainly
/// inside with a &lt;= MaxAccuracyMeters; denied/unavailable/missing
/// answers orders.dine_in_location_required, certainly outside
/// orders.dine_in_outside_area, and uncertain / too-inaccurate /
/// invalid-fix orders.dine_in_accuracy_too_low. An invalid fix
/// (coordinates out of range, accuracy outside 0..10000 m) counts
/// as unavailable under check. Evaluation happens only AFTER the
/// table token and session have validated, so these distinct codes
/// are no validity oracle.
/// </summary>
public static class DineInVerificationEvaluator
{
    public const string LocationRequiredCode = "orders.dine_in_location_required";
    public const string OutsideAreaCode = "orders.dine_in_outside_area";
    public const string AccuracyTooLowCode = "orders.dine_in_accuracy_too_low";

    private enum FixState { Usable, Denied, Unavailable, Invalid }
    private enum AreaVerdict { CertainlyInside, CertainlyOutside, Uncertain }

    public static DineInVerificationVerdict Evaluate(
        BranchDineInVerificationDto? config,
        decimal? latitude, decimal? longitude, decimal? accuracyMeters,
        string? locationStatus)
    {
        var policy = config?.Policy?.Trim().ToLowerInvariant();
        var areaMode = config?.AreaMode?.Trim().ToLowerInvariant();
        if (config is null
            || policy is null or DineInVerificationPolicies.QrOnly
            || areaMode is null or DineInVerificationAreaModes.Disabled)
            return new DineInVerificationVerdict(
                true, DineInVerificationOutcomes.NotRequired, null, null);

        // Q-07 (L5-06): fail CLOSED on unknown policy/area words.
        // DB check constraints make these unreachable today, but the
        // evaluator itself must never fall through as `check`
        // (allow-with-outcome) on a word it does not understand —
        // a future/corrupt value refuses plainly instead. Honesty:
        // `check` only refuses a certainly-outside honest fix; it
        // does not prove presence (denied/unavailable/uncertain and
        // spoofed fixes still order, outcome recorded for staff).
        if (policy is not (DineInVerificationPolicies.Check or DineInVerificationPolicies.Strict)
            || areaMode is not (DineInVerificationAreaModes.Radius or DineInVerificationAreaModes.Polygon))
            return new DineInVerificationVerdict(false,
                DineInVerificationOutcomes.Uncertain, AccuracyTooLowCode, null);

        var strict = policy == DineInVerificationPolicies.Strict;
        var maxAccuracy = config.MaxAccuracyMeters;
        var (state, accuracy) = ClassifyFix(latitude, longitude, accuracyMeters, locationStatus);
        var roundedAccuracy = state == FixState.Usable
            ? (int)Math.Round(accuracy, MidpointRounding.AwayFromZero)
            : (int?)null;

        if (state != FixState.Usable)
        {
            if (!strict)
                return new DineInVerificationVerdict(true,
                    state == FixState.Denied
                        ? DineInVerificationOutcomes.Denied
                        : DineInVerificationOutcomes.Unavailable,
                    null, null);
            return new DineInVerificationVerdict(false,
                state == FixState.Denied
                    ? DineInVerificationOutcomes.Denied
                    : DineInVerificationOutcomes.Unavailable,
                state == FixState.Invalid ? AccuracyTooLowCode : LocationRequiredCode,
                null);
        }

        var verdict = JudgeArea(config, areaMode, latitude!.Value, longitude!.Value, accuracy);
        if (verdict == AreaVerdict.CertainlyOutside)
            return new DineInVerificationVerdict(false,
                DineInVerificationOutcomes.Uncertain, OutsideAreaCode, roundedAccuracy);

        var accurateEnough = accuracy <= maxAccuracy;
        if (verdict == AreaVerdict.CertainlyInside && accurateEnough)
            return new DineInVerificationVerdict(true,
                DineInVerificationOutcomes.Verified, null, roundedAccuracy);

        // Uncertain area verdict, or certainly inside on a fix too
        // inaccurate for the branch maximum.
        return strict
            ? new DineInVerificationVerdict(false,
                DineInVerificationOutcomes.Uncertain, AccuracyTooLowCode, roundedAccuracy)
            : new DineInVerificationVerdict(true,
                DineInVerificationOutcomes.Uncertain, null, roundedAccuracy);
    }

    private static (FixState State, double Accuracy) ClassifyFix(
        decimal? latitude, decimal? longitude, decimal? accuracyMeters, string? locationStatus)
    {
        var status = locationStatus?.Trim().ToLowerInvariant();
        if (latitude is null && longitude is null && accuracyMeters is null)
            return (status == "denied" ? FixState.Denied : FixState.Unavailable, 0d);
        // A partial or out-of-range fix is invalid, never half-trusted:
        // coordinates must pair and be in range, accuracy must be a
        // plausible browser figure (0..10000 m).
        if (latitude is not { } lat || longitude is not { } lng
            || lat is < -90m or > 90m || lng is < -180m or > 180m
            || accuracyMeters is not { } accuracy || accuracy is < 0m or > 10000m)
            return (FixState.Invalid, 0d);
        return (FixState.Usable, (double)accuracy);
    }

    private static AreaVerdict JudgeArea(
        BranchDineInVerificationDto config, string? areaMode,
        decimal latitude, decimal longitude, double accuracy)
    {
        if (areaMode == DineInVerificationAreaModes.Radius)
        {
            if (config.CenterLatitude is not { } centerLat
                || config.CenterLongitude is not { } centerLng
                || config.RadiusMeters is not { } radius)
                return AreaVerdict.Uncertain; // corrupt config never verifies
            var distance = GeoDistance.DistanceKm(centerLat, centerLng, latitude, longitude) * 1000d;
            if (distance + accuracy <= radius) return AreaVerdict.CertainlyInside;
            if (distance - accuracy > radius) return AreaVerdict.CertainlyOutside;
            return AreaVerdict.Uncertain;
        }
        if (areaMode == DineInVerificationAreaModes.Polygon)
        {
            var ring = config.Polygon?
                .Select(p => new GeoPointDto(p.Latitude, p.Longitude)).ToArray();
            if (ring is null || ring.Length < 3) return AreaVerdict.Uncertain;
            var inside = GeoPolygon.Contains(ring, latitude, longitude);
            var toRing = GeoPolygon.DistanceToRingMeters(ring, latitude, longitude);
            if (toRing <= accuracy) return AreaVerdict.Uncertain;
            return inside ? AreaVerdict.CertainlyInside : AreaVerdict.CertainlyOutside;
        }
        return AreaVerdict.Uncertain;
    }
}
