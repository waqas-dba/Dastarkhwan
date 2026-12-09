using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of a tenant manual-payment submission. Rules lifted
/// verbatim from the compound condition at the top of
/// SubscriptionService.SubmitPaymentAsync (SubscriptionPaymentOperations):
/// method required, trimmed length at most 40; payment reference required, at
/// most 120; idempotency key required, at most 120; amount positive — all under
/// the service's single compound message, exactly as the compound condition
/// answered. The invoice-id requirement is a required-field basic (plan §C.1
/// rule 7). Everything after the shape check stays in the service: the reserved
/// CASH- reference prefix, the payment-method vocabulary (D-037),
/// idempotency replay/conflict, amount-vs-outstanding, reference uniqueness
/// (D-031) and the payment-date window are business/database rules with their
/// own dedicated failure codes.
/// </summary>
public sealed class SubmitManualPaymentRequestValidator : AbstractValidator<SubmitManualPaymentRequest>
{
    private const string CompoundMessage =
        "Method, payment reference, idempotency key and a positive amount are required.";

    public SubmitManualPaymentRequestValidator()
    {
        RuleFor(request => request.Method)
            .Must(method => !string.IsNullOrWhiteSpace(method) && method.Trim().Length <= 40)
            .WithMessage(CompoundMessage);

        RuleFor(request => request.Reference)
            .Must(reference => !string.IsNullOrWhiteSpace(reference) && reference.Trim().Length <= 120)
            .WithMessage(CompoundMessage);

        RuleFor(request => request.IdempotencyKey)
            .Must(key => !string.IsNullOrWhiteSpace(key) && key.Trim().Length <= 120)
            .WithMessage(CompoundMessage);

        RuleFor(request => request.Amount)
            .Must(amount => amount > 0m)
            .WithMessage(CompoundMessage);

        RuleFor(request => request.InvoiceId)
            .Must(id => id != Guid.Empty)
            .WithMessage("Invoice id is required.");
    }
}
