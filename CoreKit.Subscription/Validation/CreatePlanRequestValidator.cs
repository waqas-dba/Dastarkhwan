using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Services;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of a plan-creation request. Rules lifted verbatim from
/// SubscriptionService.CreatePlanAsync and its ValidatePlanInput helper
/// (SubscriptionPlanOperations), in the order the service checks them: visibility
/// defined; name required, at most 160 (the plan code is auto-generated
/// from the name server-side, T7 — a Code value in the request is ignored
/// and therefore not validated);
/// prices under the D-100 money standard (range
/// [0, SubscriptionOptions.MaxSubscriptionPrice], at most two decimal places —
/// rejected, never rounded); currency a three-letter code; trial days 0–365 and
/// grace days 0–90; entitlements present, with each input's feature key required
/// (EntitlementInputValidator). Plan-code generation/collision handling and
/// the entitlement existence/duplicate/value checks are database/business
/// checks and stay in the service (subscription.invalid_entitlement).
/// </summary>
public sealed class CreatePlanRequestValidator : AbstractValidator<CreatePlanRequest>
{
    private readonly decimal _maxPrice;

    public CreatePlanRequestValidator(SubscriptionOptions? options = null)
    {
        // Mirrors SubscriptionService.ValidateMoney: the bound is the module's
        // configured maximum price, defaulting to the SubscriptionOptions default.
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
        // shape as a rate-table write (0-100, at most 4dp) when set;
        // null means the plan sets no rate. Who may CHANGE the stored
        // draft value is the service-layer SoD check, not shape.
        RuleFor(request => request.CommissionRatePercent)
            .Must(rate => rate is null || rate is >= 0m and <= 100m)
            .WithMessage(CommissionRatePercentRules.RangeMessage)
            .Must(rate => rate is null || decimal.Round(rate.Value, 4) == rate.Value)
            .WithMessage(CommissionRatePercentRules.PrecisionMessage);
    }

    // The service's NormalizeCurrency + length/letter check, as a predicate:
    // the trimmed, upper-cased value must be exactly three A–Z letters.
    private static bool IsThreeLetterCurrency(string? currency)
    {
        var normalized = (currency ?? "").Trim().ToUpperInvariant();
        return normalized.Length == 3 && normalized.All(c => c is >= 'A' and <= 'Z');
    }
}
