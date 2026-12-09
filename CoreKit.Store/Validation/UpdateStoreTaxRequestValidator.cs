using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a store-tax update. The rule is lifted verbatim
/// from StoreService.UpdateStoreTaxAsync: the rate must lie in 0–100 with at
/// most two decimal places (reject, never round — the D-100 posture applied
/// to a percentage), under the service's message.
/// </summary>
public sealed class UpdateStoreTaxRequestValidator : AbstractValidator<UpdateStoreTaxRequest>
{
    public UpdateStoreTaxRequestValidator()
    {
        RuleFor(request => request.TaxRatePercent)
            .Must(rate => rate >= 0m && rate <= 100m && decimal.Round(rate, 2) == rate)
            .WithMessage("The tax rate must be a percentage between 0 and 100 with at most two decimal places.");
    }
}
