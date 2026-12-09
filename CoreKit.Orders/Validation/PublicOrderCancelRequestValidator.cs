using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates a customer self-cancel (A-11, D-129). The single rule is
/// lifted verbatim from CancelPublicOrderAsync: the reason's trimmed
/// length must fit the 500-char history column. Runs at the former check's
/// position — after the phone-matched lookup, the dine-in exclusion, the
/// state gate and the D-115 refund gate.
///
/// The Phone carries NO rule (audit S-5): it is half of the lookup
/// credential (order number + phone), and an un-normalizable or
/// non-matching phone must keep answering the one identical
/// orders.not_found from FindPublicOrderAsync — never a distinguishable
/// validation failure. No reason is REQUIRED on this plane (the transition
/// table demands none from PendingConfirmation); only its length is shape.
/// </summary>
public sealed class PublicOrderCancelRequestValidator : AbstractValidator<PublicOrderCancelRequest>
{
    public PublicOrderCancelRequestValidator()
    {
        RuleFor(request => request.Reason)
            .Must(reason => (reason?.Trim().Length ?? 0) <= 500)
            .WithMessage("The reason exceeds its maximum length of 500 characters.");
    }
}
