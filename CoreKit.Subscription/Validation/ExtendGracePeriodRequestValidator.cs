using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of a grace-period extension request (D-041). Rules lifted
/// verbatim from SubscriptionService.ExtendGracePeriodAsync
/// (SubscriptionTenantOperations): additional days within 1–90, a reason is
/// required, and the trimmed reason is at most 500 characters. Unlike the other
/// Subscription validators, failures of this one do NOT map to the generic
/// subscription.validation code: the service maps a days failure to its existing
/// subscription.grace_extension_days_invalid code and a reason failure to
/// subscription.grace_extension_reason_required, preserving the operation's
/// dedicated failure surface exactly. Which subscription states may be extended
/// is a business check and stays in the service
/// (subscription.grace_extension_not_allowed).
/// </summary>
public sealed class ExtendGracePeriodRequestValidator : AbstractValidator<ExtendGracePeriodRequest>
{
    public ExtendGracePeriodRequestValidator()
    {
        RuleFor(request => request.AdditionalDays)
            .Must(days => days is >= 1 and <= 90)
            .WithMessage("Grace extension must be from 1 to 90 days.");

        RuleFor(request => request.Reason)
            .Must(reason => !string.IsNullOrWhiteSpace(reason))
            .WithMessage("A reason for the grace extension is required.")
            .Must(reason => reason is null || reason.Trim().Length <= 500)
            .WithMessage("The grace extension reason must be 500 characters or fewer.");
    }
}
