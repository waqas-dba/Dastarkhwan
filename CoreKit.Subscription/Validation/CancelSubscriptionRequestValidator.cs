using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of a subscription-cancellation request. Deliberately
/// rule-free: the request carries only a scheduling flag and an optional reason,
/// and SubscriptionService.RequestCancellationAsync has never shape-checked
/// either (the reason is cleaned/truncated by CleanReason when recorded, never
/// rejected). The validator exists so the cancellation operation executes
/// through the same service-boundary validation point as every other
/// Subscription operation.
/// </summary>
public sealed class CancelSubscriptionRequestValidator : AbstractValidator<CancelSubscriptionRequest>
{
    public CancelSubscriptionRequestValidator()
    {
    }
}
