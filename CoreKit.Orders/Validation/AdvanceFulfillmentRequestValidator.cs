using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates a fulfillment advance (design §8; reason leg D-124, B-05). The
/// single rule is lifted verbatim from AdvanceFulfillmentAsync: the
/// reason's trimmed length must fit the 500-char history column (ORD-17
/// F-6). Runs at the former check's position — after the permission guard,
/// order load, suspended-tenant guard and concurrency check, before the
/// Ready/chain legality check, which stays in the service with
/// OrderStatusTransitions.
/// </summary>
public sealed class AdvanceFulfillmentRequestValidator : AbstractValidator<AdvanceFulfillmentRequest>
{
    public AdvanceFulfillmentRequestValidator()
    {
        RuleFor(request => request.Reason)
            .Must(reason => (reason?.Trim().Length ?? 0) <= 500)
            .WithMessage("The reason exceeds its maximum length of 500 characters.");
    }
}
