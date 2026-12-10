using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a branch delivery-settings update. Rules lifted
/// verbatim from StoreService.UpdateBranchDeliverySettingsAsync, in the
/// order the service checks them: the delivery fee must satisfy the module's
/// D-100 money rule (StoreService.ValidateStoreMoney — at least 0, at most
/// two decimal places, delegated so the message can never diverge); the
/// radius, when set, must be positive, at most 20,000 km and at most two
/// decimal places. A null radius is valid (no geo restriction).
/// A6 appends the service-area shape rules at the end, in the same
/// delegating style: the area type must be one of the two known values
/// (null = radius, the backward-compatible default), and a supplied
/// polygon must satisfy StoreService.ValidateDeliveryPolygon — required
/// outright when the effective area type is polygon.
/// </summary>
public sealed class UpdateBranchDeliverySettingsRequestValidator : AbstractValidator<UpdateBranchDeliverySettingsRequest>
{
    public UpdateBranchDeliverySettingsRequestValidator()
    {
        RuleFor(request => request.DeliveryFeeAmount)
            .Must(fee => StoreService.ValidateStoreMoney(fee, "delivery fee") is null)
            .WithMessage((_, fee) => StoreService.ValidateStoreMoney(fee, "delivery fee") ?? string.Empty);

        When(request => request.DeliveryRadiusKm is not null, () =>
        {
            RuleFor(request => request.DeliveryRadiusKm)
                .Must(radius => radius is { } value
                    && value > 0m && value <= 20000m && decimal.Round(value, 2) == value)
                .WithMessage("The delivery radius must be a positive number of kilometres up to 20,000 with at most two decimal places.");
        });

        RuleFor(request => request.DeliveryAreaType)
            .Must(areaType => StoreService.NormalizeDeliveryAreaType(areaType) is not null)
            .WithMessage("The delivery area type must be 'radius' or 'polygon'.");

        When(request => request.DeliveryPolygon is not null, () =>
        {
            RuleFor(request => request.DeliveryPolygon)
                .Must(polygon => StoreService.ValidateDeliveryPolygon(polygon) is null)
                .WithMessage((_, polygon) => StoreService.ValidateDeliveryPolygon(polygon) ?? string.Empty);
        });

        // Polygon mode with NO polygon in the request is only valid when
        // the branch already holds one (the service resolves the effective
        // ring — a null polygon in the request means "keep the stored
        // ring"); that cross-field fact is a service check, not a shape
        // rule, and lives in UpdateBranchDeliverySettingsAsync.
    }
}
