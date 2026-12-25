using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Services;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of a draft-plan update request. Rules lifted verbatim from
/// SubscriptionService.UpdateDraftAsync and its ValidatePlanInput helper
/// (SubscriptionPlanOperations) — the same plan-input rules as
/// CreatePlanRequestValidator, minus the plan code (a draft update carries none;
/// the service passes a placeholder code to the shared helper). The D-100 money
/// standard applies identically (the service re-checked both prices against it
/// after the shared helper; the validator is now the single check). Draft
/// existence and the entitlement existence/duplicate/value checks stay in the
/// service (subscription.draft_missing / subscription.invalid_entitlement).
/// </summary>
public sealed class UpdateDraftPlanRequestValidator : AbstractValidator<UpdateDraftPlanRequest>
{
    private readonly decimal _maxPrice;

    public UpdateDraftPlanRequestValidator(SubscriptionOptions? options = null)
    {
        _maxPrice = options?.MaxSubscriptionPrice ?? new SubscriptionOptions().MaxSubscriptionPrice;

        RuleFor(request => request.Visibility)
            .Must(visibility => Enum.IsDefined(visibility))
            .WithMessage("Plan visibility is invalid.");

        RuleFor(request => request.Name)
            .Must(name => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 160)
            .WithMessage("Plan name is required and limited to 160 characters.");

        RuleFor(request => request.Description)
            .Must(d => d is null || d.Trim().Length <= 2000)
            .WithMessage("Plan description is limited to 2000 characters.");

        RuleFor(request => request.DisplayOrder)
            .Must(order => order >= 0)
            .WithMessage("Display order cannot be negative.");

        RuleFor(request => request.MonthlyPrice)
            .Must(price => price >= 0m && price <= _maxPrice)
            .WithMessage("Prices must fit the supported non-negative currency range.")
            .Must(price => decimal.Round(price, 2) == price)
            .WithMessage("Prices must have at most two decimal places.");

        RuleFor(request => request.AnnualPrice)
            .Must(price => price >= 0m && price <= _maxPrice)
            .WithMessage("Prices must fit the supported non-negative currency range.")
            .Must(price => decimal.Round(price, 2) == price)
            .WithMessage("Prices must have at most two decimal places.");

        RuleFor(request => request.Currency)
            .Must(IsThreeLetterCurrency)
            .WithMessage("Currency must be a three-letter code.");

        RuleFor(request => request.TrialDays)
            .Must(days => days is >= 0 and <= 365)
            .WithMessage("Trial and grace periods are outside the supported range.");

        RuleFor(request => request.GracePeriodDays)
            .Must(days => days is >= 0 and <= 90)
            .WithMessage("Trial and grace periods are outside the supported range.");

        RuleFor(request => request.Entitlements)
            .Must(entitlements => entitlements is not null)
            .WithMessage("Entitlements are required.");

        RuleForEach(request => request.Entitlements)
            .SetValidator(new EntitlementInputValidator());

        // BILL-03: the plan commission rate obeys the same percent
        // shape as a rate-table write (0-100, at most 4dp) when a value
        // is submitted; absent (keep stored) and explicit null (clear)
        // carry no shape. Who may CHANGE the stored draft value is
        // the service-layer SoD check, not shape.
        RuleFor(request => request.CommissionRatePercent)
            .Must(rate => rate.Value is null || rate.Value is >= 0m and <= 100m)
            .WithMessage(CommissionRatePercentRules.RangeMessage)
            .Must(rate => rate.Value is null || decimal.Round(rate.Value.Value, 4) == rate.Value.Value)
            .WithMessage(CommissionRatePercentRules.PrecisionMessage);
    }

    private static bool IsThreeLetterCurrency(string? currency)
    {
        var normalized = (currency ?? "").Trim().ToUpperInvariant();
        return normalized.Length == 3 && normalized.All(c => c is >= 'A' and <= 'Z');
    }
}
