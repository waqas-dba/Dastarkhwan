using CoreKit.Delivery.Contracts;
using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>Store boundary shape rules: circle needs centre + positive
/// radius (building-scale cap 50 km), polygon needs a valid ring under
/// the same 100-corner rule as delivery areas. Grandfathering a stored
/// over-cap ring is the service's leg (it knows the stored ring).</summary>
public sealed class SaveStoreBoundaryRequestValidator
    : AbstractValidator<SaveStoreBoundaryRequest>
{
    public SaveStoreBoundaryRequestValidator()
    {
        RuleFor(request => request.ShapeType)
            .Must(shape => shape?.Trim().ToLowerInvariant()
                is StoreBoundaryShapeTypes.Circle or StoreBoundaryShapeTypes.Polygon)
            .WithMessage("Choose how the shop boundary is set: a circle around the building, or draw it on the map.");
        When(request => request.ShapeType?.Trim().ToLowerInvariant()
                == StoreBoundaryShapeTypes.Circle, () =>
        {
            RuleFor(request => request.CenterLatitude)
                .Must(lat => lat is >= -90m and <= 90m)
                .WithMessage("Put the circle centre on the map first.");
            RuleFor(request => request.CenterLongitude)
                .Must(lng => lng is >= -180m and <= 180m)
                .WithMessage("Put the circle centre on the map first.");
            RuleFor(request => request.RadiusKm)
                .Must(radius => radius is { } value && value > 0m && value <= 50m
                    && decimal.Round(value, 2) == value)
                .WithMessage("The boundary circle must be wider than zero and at most 50 km.");
            RuleFor(request => request.Polygon)
                .Must(polygon => polygon is null || polygon.Count == 0)
                .WithMessage("A circle boundary does not take a drawn shape. Clear the shape or choose to draw the boundary.");
        });
        When(request => request.ShapeType?.Trim().ToLowerInvariant()
                == StoreBoundaryShapeTypes.Polygon, () =>
        {
            RuleFor(request => request.RadiusKm)
                .Must(radius => radius is null)
                .WithMessage("A drawn boundary does not take a distance. Clear the distance or choose a circle boundary.");
            RuleFor(request => request.Polygon)
                .Must(polygon => GeoPolygon.Validate(polygon,
                    grandfatheredDistinct: polygon?.Distinct().Count() ?? 0) is null)
                .WithMessage((_, polygon) => GeoPolygon.Validate(polygon,
                    grandfatheredDistinct: polygon?.Distinct().Count() ?? 0)
                    ?? string.Empty);
        });
    }
}
