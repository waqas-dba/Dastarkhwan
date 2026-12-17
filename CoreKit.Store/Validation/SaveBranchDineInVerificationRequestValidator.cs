using CoreKit.Delivery.Contracts;
using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>Dine-in verification shape rules (table ordering,
/// 2026-12-16): mode/policy vocabularies, radius centre paired and
/// in range with whole metres 10..5000, polygon ring valid under
/// the shared GeoPolygon rules (at least 3, at most 100 corners),
/// a non-qr_only policy requires a real area, accuracy ceiling
/// 10..1000 m. The unused geometry legs must be absent (the XOR
/// the database check constraint restates).</summary>
public sealed class SaveBranchDineInVerificationRequestValidator
    : AbstractValidator<SaveBranchDineInVerificationRequest>
{
    public SaveBranchDineInVerificationRequestValidator()
    {
        RuleFor(request => request.AreaMode)
            .Must(mode => Normalize(mode) is DineInVerificationAreaModes.Disabled
                or DineInVerificationAreaModes.Radius
                or DineInVerificationAreaModes.Polygon)
            .WithMessage("Choose how the dine-in area is set: off, a circle around the branch, or draw it on the map.");
        RuleFor(request => request.Policy)
            .Must(policy => Normalize(policy) is DineInVerificationPolicies.QrOnly
                or DineInVerificationPolicies.Check
                or DineInVerificationPolicies.Strict)
            .WithMessage("Choose the dine-in check: QR code only, check the guest is nearby, or require the guest to be inside the area.");
        // E-01: optional on the wire (null preserves the stored
        // mode); when sent it must be one of the two plain rules.
        RuleFor(request => request.ActivationMode)
            .Must(mode => mode is null
                || Normalize(mode) is DineInActivationModes.ScanAndOrder
                    or DineInActivationModes.WaiterActivation)
            .WithMessage("Choose how table ordering starts: guests order straight away, or a waiter opens the table first.");
        RuleFor(request => request.MaxAccuracyMeters)
            .Must(value => value is >= 10 and <= 1000)
            .WithMessage("The location accuracy limit must be between 10 and 1000 metres.");
        RuleFor(request => request)
            .Must(request => Normalize(request.Policy) == DineInVerificationPolicies.QrOnly
                || Normalize(request.AreaMode) != DineInVerificationAreaModes.Disabled)
            .WithMessage("Set a dine-in area first, or keep the check as QR code only.");

        When(request => Normalize(request.AreaMode) == DineInVerificationAreaModes.Disabled, () =>
        {
            RuleFor(request => request)
                .Must(request => request.CenterLatitude is null
                    && request.CenterLongitude is null
                    && request.RadiusMeters is null
                    && (request.Polygon is null || request.Polygon.Count == 0))
                .WithMessage("A switched-off dine-in area does not take a circle or a drawn shape.");
        });
        When(request => Normalize(request.AreaMode) == DineInVerificationAreaModes.Radius, () =>
        {
            RuleFor(request => request.CenterLatitude)
                .Must(lat => lat is >= -90m and <= 90m)
                .WithMessage("Put the circle centre on the map first.");
            RuleFor(request => request.CenterLongitude)
                .Must(lng => lng is >= -180m and <= 180m)
                .WithMessage("Put the circle centre on the map first.");
            RuleFor(request => request.RadiusMeters)
                .Must(radius => radius is >= 10 and <= 5000)
                .WithMessage("The dine-in circle must be between 10 and 5000 metres wide.");
            RuleFor(request => request.Polygon)
                .Must(polygon => polygon is null || polygon.Count == 0)
                .WithMessage("A circle area does not take a drawn shape. Clear the shape or choose to draw the area.");
        });
        When(request => Normalize(request.AreaMode) == DineInVerificationAreaModes.Polygon, () =>
        {
            RuleFor(request => request)
                .Must(request => request.CenterLatitude is null
                    && request.CenterLongitude is null
                    && request.RadiusMeters is null)
                .WithMessage("A drawn area does not take a circle centre or distance.");
            RuleFor(request => request.Polygon)
                .Must(polygon => GeoPolygon.Validate(ToRing(polygon), maxDistinctPoints: 100) is null)
                // GeoPolygon's shared messages say "delivery"; this
                // surface renames them so the owner reads dine-in words.
                .WithMessage((_, polygon) => (GeoPolygon.Validate(ToRing(polygon), maxDistinctPoints: 100)
                    ?? string.Empty)
                    .Replace("delivery polygon", "dine-in area")
                    .Replace("delivery area", "dine-in area"));
        });
    }

    private static string? Normalize(string? value) => value?.Trim().ToLowerInvariant();

    private static GeoPointDto[]? ToRing(IReadOnlyList<DineInPolygonPointDto>? polygon)
        => polygon?.Select(p => new GeoPointDto(p.Latitude, p.Longitude)).ToArray();
}
