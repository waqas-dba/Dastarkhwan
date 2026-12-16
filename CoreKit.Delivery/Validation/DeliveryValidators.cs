using CoreKit.Delivery.Contracts;
using CoreKit.Delivery.Services;
using FluentValidation;

namespace CoreKit.Delivery.Validation;

/// <summary>Delivery settings shape rules, lifted verbatim from the former
/// Store delivery-settings validator (fee money rule, radius bounds,
/// area-type/polygon rules).</summary>
public sealed class UpdateDeliverySettingsRequestValidator : AbstractValidator<UpdateDeliverySettingsRequest>
{
    public UpdateDeliverySettingsRequestValidator()
    {
        RuleFor(request => request.DeliveryFeeAmount)
            .Must(fee => DeliveryService.ValidateMoney(fee, "delivery fee") is null)
            .WithMessage((_, fee) => DeliveryService.ValidateMoney(fee, "delivery fee") ?? string.Empty);
        When(request => request.DeliveryRadiusKm is not null, () =>
        {
            RuleFor(request => request.DeliveryRadiusKm)
                // Positive + 2dp shape only: the radius CAP is the
                // platform-configurable Delivery:MaxZoneRadiusMeters,
                // enforced in the service (with grandfathering for a
                // stored over-cap radius) where options are known.
                .Must(radius => radius is { } value
                    && value > 0m && decimal.Round(value, 2) == value)
                .WithMessage("The delivery radius must be a positive number of kilometres with at most two decimal places.");
        });
        RuleFor(request => request.DeliveryAreaType)
            .Must(areaType => DeliveryService.NormalizeAreaType(areaType) is not null)
            .WithMessage("The delivery area type must be 'radius' or 'polygon'.");
        When(request => request.DeliveryPolygon is not null, () =>
        {
            // Shape rules here; the vertex cap (platform-configurable,
            // grandfathered for stored rings) is enforced in the service
            // where the stored ring and configuration are known.
            RuleFor(request => request.DeliveryPolygon)
                .Must(polygon => DeliveryService.ValidatePolygon(polygon,
                    grandfatheredDistinct: polygon!.Distinct().Count()) is null)
                .WithMessage((_, polygon) => DeliveryService.ValidatePolygon(polygon,
                    grandfatheredDistinct: polygon!.Distinct().Count()) ?? string.Empty);
        });
    }
}

/// <summary>Check coordinates, when supplied, must be in range.</summary>
public sealed class DeliveryCheckRequestValidator : AbstractValidator<DeliveryCheckRequest>
{
    public DeliveryCheckRequestValidator()
    {
        RuleFor(request => request.Latitude)
            .Must(lat => lat is null || lat is >= -90m and <= 90m)
            .WithMessage("The latitude must be between -90 and 90.");
        RuleFor(request => request.Longitude)
            .Must(lng => lng is null || lng is >= -180m and <= 180m)
            .WithMessage("The longitude must be between -180 and 180.");
    }
}

/// <summary>Rule-free: membership/order-state are business checks.</summary>
public sealed class AssignDeliveryRiderRequestValidator : AbstractValidator<AssignDeliveryRiderRequest>
{
}

/// <summary>Reason length (500-char history column), former Orders rule.
/// Audit D-10: a DeliveryFailed transition must record why.</summary>
public sealed class DeliveryTransitionRequestValidator : AbstractValidator<DeliveryTransitionRequest>
{
    public DeliveryTransitionRequestValidator()
    {
        RuleFor(request => request.Reason)
            .Must((request, reason) => request.TargetStatus != DeliveryStatus.DeliveryFailed
                || !string.IsNullOrWhiteSpace(reason))
            .WithMessage("A reason is required when a delivery is marked as failed.")
            .Must(reason => (reason?.Trim().Length ?? 0) <= 500)
            .WithMessage("The reason exceeds its maximum length of 500 characters.");
        RuleFor(request => request.TargetStatus)
            .Must(status => Enum.IsDefined(status))
            .WithMessage("The target delivery status is not valid.");
    }
}

/// <summary>Zone name/shape rules. Geometry itself (ring validity, vertex
/// cap with grandfathering, circle radius + branch pin) is validated in
/// the service via the same ValidatePolygon helper, where configuration
/// and the stored ring are known.</summary>
public sealed class CreateDeliveryZoneRequestValidator : AbstractValidator<CreateDeliveryZoneRequest>
{
    public CreateDeliveryZoneRequestValidator()
    {
        RuleFor(request => request.Name)
            .Must(name => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 80)
            .WithMessage("Give this delivery area a short name (up to 80 characters), like 'City centre'.");
        RuleFor(request => request.ShapeType)
            .Must(shape => shape?.Trim().ToLowerInvariant()
                is DeliveryZoneShapeTypes.Polygon or DeliveryZoneShapeTypes.Circle)
            .WithMessage("Choose how this delivery area is set: draw it on the map, or a distance around the branch.");
    }
}

public sealed class UpdateDeliveryZoneRequestValidator : AbstractValidator<UpdateDeliveryZoneRequest>
{
    public UpdateDeliveryZoneRequestValidator()
    {
        RuleFor(request => request.Name)
            .Must(name => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 80)
            .WithMessage("Give this delivery area a short name (up to 80 characters), like 'City centre'.");
        RuleFor(request => request.ShapeType)
            .Must(shape => shape?.Trim().ToLowerInvariant()
                is DeliveryZoneShapeTypes.Polygon or DeliveryZoneShapeTypes.Circle)
            .WithMessage("Choose how this delivery area is set: draw it on the map, or a distance around the branch.");
    }
}
