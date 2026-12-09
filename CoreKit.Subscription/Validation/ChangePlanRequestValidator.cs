using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of a tenant plan-change request. The billing-cycle rule
/// is lifted verbatim from SubscriptionService.RequestChangeAsync
/// (SubscriptionTenantOperations: a defined BillingCycle); the plan-version
/// requirement is a required-field basic (plan §C.1 rule 7). The
/// at-next-renewal policy, the subscription's transition state and the target
/// version's availability are business checks and stay in the service
/// (subscription.policy / subscription.transition / subscription.plan_unavailable).
/// </summary>
public sealed class ChangePlanRequestValidator : AbstractValidator<ChangePlanRequest>
{
    public ChangePlanRequestValidator()
    {
        RuleFor(request => request.BillingCycle)
            .Must(cycle => Enum.IsDefined(cycle))
            .WithMessage("Billing cycle is invalid.");

        RuleFor(request => request.PlanVersionId)
            .Must(id => id != Guid.Empty)
            .WithMessage("Plan version is required.");
    }
}
