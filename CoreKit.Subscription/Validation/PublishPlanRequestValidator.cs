using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of a plan-publish request. Deliberately rule-free: the
/// request's only field, EffectiveAtUtc, has no static shape rule — its one
/// existing check ("Effective date cannot be in the past.") is relative to the
/// current time, a business rule that stays in SubscriptionService.PublishAsync.
/// The validator exists so the publish operation executes through the same
/// service-boundary validation point as every other Subscription operation, and
/// so any future static rule for this request has its home already wired.
/// </summary>
public sealed class PublishPlanRequestValidator : AbstractValidator<PublishPlanRequest>
{
    public PublishPlanRequestValidator()
    {
    }
}
