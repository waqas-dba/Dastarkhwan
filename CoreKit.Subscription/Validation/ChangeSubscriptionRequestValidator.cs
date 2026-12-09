using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of the shared subscription-change request (suspend,
/// reactivate, trial extension, overrides — and, through the platform endpoint's
/// translation, the SetSubscriptionOverridesRequest surface, which has no service
/// entry point of its own). Deliberately rule-free: the request carries only an
/// optional reason, which the services record through CleanReason (trimmed and
/// truncated at 500 characters) and have never rejected for shape. The validator
/// exists so those operations execute through the same service-boundary
/// validation point as every other Subscription operation.
/// </summary>
public sealed class ChangeSubscriptionRequestValidator : AbstractValidator<ChangeSubscriptionRequest>
{
    public ChangeSubscriptionRequestValidator()
    {
    }
}
