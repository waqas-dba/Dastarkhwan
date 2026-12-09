using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates a refund recording (D-115, N-04). Rules lifted verbatim from
/// RefundPaymentAsync, in the order the service checks them: the
/// idempotency key is required at ≤ 120 chars; the reference's trimmed
/// length fits its 120-char column (ORD-17 F-6); the amount satisfies the
/// D-100 money standard (OrdersMoney, delegated to so the messages can
/// never diverge) and is positive.
///
/// DEDICATED CODE PRESERVED: as on the payment path, the service maps a
/// failure on <see cref="RefundOrderPaymentRequest.Amount"/> to
/// orders.invalid_amount and every other failure to orders.validation.
/// What stays in the service: the idempotent-replay comparison, the
/// nothing-to-refund refusal and the refund ≤ collected leg — all
/// state-dependent business invariants.
/// </summary>
public sealed class RefundOrderPaymentRequestValidator : AbstractValidator<RefundOrderPaymentRequest>
{
    public RefundOrderPaymentRequestValidator()
    {
        RuleFor(request => request.IdempotencyKey)
            .Must(key => !string.IsNullOrWhiteSpace(key) && key.Length <= 120)
            .WithMessage("An idempotency key of at most 120 characters is required.");

        RuleFor(request => request.Reference)
            .Must(reference => (reference?.Trim().Length ?? 0) <= 120)
            .WithMessage("The refund reference exceeds its maximum length of 120 characters.");

        RuleFor(request => request.Amount)
            .Must(amount => OrdersMoney.Validate(amount, "amount") is null && amount > 0m)
            .WithMessage((request, _) => OrdersMoney.Validate(request.Amount, "amount")
                ?? "The amount must be greater than zero.");
    }
}
