using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates a payment recording (design §10). Rules lifted verbatim from
/// RecordPaymentAsync, in the order the service checks them: the
/// idempotency key is required at ≤ 120 chars; the reference's trimmed
/// length fits its 120-char column (ORD-17 F-6); the amount satisfies the
/// D-100 money standard (OrdersMoney, delegated to so the messages can
/// never diverge) and is positive.
///
/// DEDICATED CODE PRESERVED: the service maps a failure on
/// <see cref="RecordOrderPaymentRequest.Amount"/> to orders.invalid_amount
/// and every other failure to orders.validation — the two codes this
/// operation has always used — by inspecting the first error's property
/// name. What stays in the service: the idempotent-replay comparison, the
/// already-paid and cancelled/rejected refusals, and the exact-outstanding
/// rule (partial/overpayment) — all state-dependent business invariants.
/// </summary>
public sealed class RecordOrderPaymentRequestValidator : AbstractValidator<RecordOrderPaymentRequest>
{
    public RecordOrderPaymentRequestValidator()
    {
        RuleFor(request => request.IdempotencyKey)
            .Must(key => !string.IsNullOrWhiteSpace(key) && key.Length <= 120)
            .WithMessage("An idempotency key of at most 120 characters is required.");

        RuleFor(request => request.Reference)
            .Must(reference => (reference?.Trim().Length ?? 0) <= 120)
            .WithMessage("The payment reference exceeds its maximum length of 120 characters.");

        RuleFor(request => request.Amount)
            .Must(amount => OrdersMoney.Validate(amount, "amount") is null && amount > 0m)
            .WithMessage((request, _) => OrdersMoney.Validate(request.Amount, "amount")
                ?? "The amount must be greater than zero.");
    }
}
