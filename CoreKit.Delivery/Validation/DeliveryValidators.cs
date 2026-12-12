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
                .Must(radius => radius is { } value
                    && value > 0m && value <= 20000m && decimal.Round(value, 2) == value)
                .WithMessage("The delivery radius must be a positive number of kilometres up to 20,000 with at most two decimal places.");
        });
        RuleFor(request => request.DeliveryAreaType)
            .Must(areaType => DeliveryService.NormalizeAreaType(areaType) is not null)
            .WithMessage("The delivery area type must be 'radius' or 'polygon'.");
        When(request => request.DeliveryPolygon is not null, () =>
        {
            RuleFor(request => request.DeliveryPolygon)
                .Must(polygon => DeliveryService.ValidatePolygon(polygon) is null)
                .WithMessage((_, polygon) => DeliveryService.ValidatePolygon(polygon) ?? string.Empty);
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
