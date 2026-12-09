using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Services;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of a platform subscription-assignment request. Rules
/// lifted verbatim from SubscriptionService.AssignAsync
/// (SubscriptionTenantOperations), in service order: tenant id required; billing
/// cycle defined (the plan-version requirement between them is a required-field
/// basic, plan §C.1 rule 7 — the service itself checked only the tenant id); an agreed price, when given, under the D-100 money standard
/// with the assignment-specific messages; an explicit trial length, when given,
/// within 0–365 days; each override's feature key required
/// (EntitlementInputValidator). Tenant existence, plan-version availability,
/// the one-current-subscription rule and the override existence/duplicate/value
/// checks are database/business checks and stay in the service. This validator
/// also covers the CustomSubscriptionAgreementRequest surface: that DTO has no
/// service entry point of its own — the platform endpoint translates it into an
/// AssignSubscriptionRequest (tenant id from the route), which is validated here.
/// </summary>
public sealed class AssignSubscriptionRequestValidator : AbstractValidator<AssignSubscriptionRequest>
{
    private readonly decimal _maxPrice;

    public AssignSubscriptionRequestValidator(SubscriptionOptions? options = null)
    {
        _maxPrice = options?.MaxSubscriptionPrice ?? new SubscriptionOptions().MaxSubscriptionPrice;

        RuleFor(request => request.TenantId)
            .Must(id => id != Guid.Empty)
            .WithMessage("Tenant id is required.");

        RuleFor(request => request.BillingCycle)
            .Must(cycle => Enum.IsDefined(cycle))
            .WithMessage("Billing cycle is invalid.");

        RuleFor(request => request.PlanVersionId)
            .Must(id => id != Guid.Empty)
            .WithMessage("Plan version is required.");

        RuleFor(request => request.AgreedPrice)
            .Must(price => price is null || (price.Value >= 0m && price.Value <= _maxPrice))
            .WithMessage("Agreed price is outside the supported currency range.")
            .Must(price => price is null || decimal.Round(price.Value, 2) == price.Value)
            .WithMessage("The agreed price must have at most two decimal places.");

        RuleFor(request => request.TrialDays)
            .Must(days => days is null or (>= 0 and <= 365))
            .WithMessage("Trial duration must be between 0 and 365 days.");

        RuleForEach(request => request.Overrides)
            .SetValidator(new EntitlementInputValidator());
    }
}
