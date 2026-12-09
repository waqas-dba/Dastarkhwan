using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates a lifecycle transition request (design §8). The single rule is
/// lifted verbatim from TransitionAsync: the reason's trimmed length must
/// fit the 500-char history column (ORD-17 F-6). Runs at the former check's
/// position — after the order load, suspended-tenant guard, concurrency
/// check, transition-legality check, refund gate and the reason-REQUIRED
/// check. That required check is deliberately NOT a rule here: whether a
/// reason is demanded depends on the (from, to) pair in
/// OrderStatusTransitions.RequiresReason — business state the service owns,
/// evaluated against the loaded order. Transition legality itself likewise
/// stays in the service.
/// </summary>
public sealed class OrderTransitionRequestValidator : AbstractValidator<OrderTransitionRequest>
{
    public OrderTransitionRequestValidator()
    {
        RuleFor(request => request.Reason)
            .Must(reason => (reason?.Trim().Length ?? 0) <= 500)
            .WithMessage("The reason exceeds its maximum length of 500 characters.");
    }
}
