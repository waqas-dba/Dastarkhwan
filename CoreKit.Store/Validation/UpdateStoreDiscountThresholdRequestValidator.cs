using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a discount-approval-threshold update. The rule is
/// lifted verbatim from StoreService.UpdateStoreDiscountThresholdAsync: null
/// is valid (it clears the tier); a set value must lie in 0–100 with at most
/// two decimal places (reject, never round), under the service's message.
/// </summary>
public sealed class UpdateStoreDiscountThresholdRequestValidator : AbstractValidator<UpdateStoreDiscountThresholdRequest>
{
    public UpdateStoreDiscountThresholdRequestValidator()
    {
        When(request => request.DiscountApprovalThresholdPercent is not null, () =>
        {
            RuleFor(request => request.DiscountApprovalThresholdPercent)
                .Must(threshold => threshold is { } value
                    && value >= 0m && value <= 100m && decimal.Round(value, 2) == value)
                .WithMessage("The discount approval threshold must be a percentage between 0 and 100 with at most two decimal places, or null to clear it.");
        });
    }
}
