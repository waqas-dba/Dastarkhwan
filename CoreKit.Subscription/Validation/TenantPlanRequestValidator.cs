using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of a tenant plan-selection request. The billing-cycle rule
/// is lifted verbatim from SubscriptionService.RequestPlanAsync
/// (SubscriptionTenantOperations: a defined BillingCycle). The plan-version
/// requirement is a required-field basic (plan §C.1 rule 7: where no prior limit
/// exists, required/format basics only) — an empty version id could previously
/// only fail later as plan_unavailable; it now fails as validation. Whether the
/// version is published, effective and public stays in the service
/// (subscription.plan_unavailable).
/// </summary>
public sealed class TenantPlanRequestValidator : AbstractValidator<TenantPlanRequest>
{
    public TenantPlanRequestValidator()
    {
        RuleFor(request => request.BillingCycle)
            .Must(cycle => Enum.IsDefined(cycle))
            .WithMessage("Billing cycle is invalid.");

        RuleFor(request => request.PlanVersionId)
            .Must(id => id != Guid.Empty)
            .WithMessage("Plan version is required.");
    }
}
