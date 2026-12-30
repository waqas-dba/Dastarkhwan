using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Services;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of an operator cash-payment recording. The amount rule is
/// lifted verbatim from SubscriptionPaymentRecorder.RecordCashPaymentAsync
/// ("A positive amount is required."); the invoice-id requirement is a
/// required-field basic (plan §C.1 rule 7). Amount-vs-outstanding, the invoice's
/// settled state and the pending-review block are business checks and stay in
/// the recorder under their existing codes (subscription.payment_amount /
/// subscription.invoice_settled / subscription.payment_pending).
/// </summary>
public sealed class RecordCashPaymentRequestValidator : AbstractValidator<RecordCashPaymentRequest>
{
    public RecordCashPaymentRequestValidator(SubscriptionOptions? options = null)
    {
        // Plan/billing Phase 4: same D-100 amount shape as a tenant
        // submission — at most two decimal places (never silently
        // rounded by the numeric(18,2) column) and at most the
        // configured maximum. Partial/over cash stays recordable.
        var maxAmount = options?.MaxSubscriptionPrice
            ?? new SubscriptionOptions().MaxSubscriptionPrice;

        RuleFor(request => request.Amount)
            .Must(amount => amount > 0m)
            .WithMessage("A positive amount is required.");

        RuleFor(request => request.Amount)
            .Must(amount => amount == decimal.Round(amount, 2)
                && amount <= maxAmount)
            .WithMessage("Amount must have at most two decimal places and not exceed the maximum payable amount.");

        // Optional caller idempotency key: bounded so the stored
        // namespaced key stays inside the 120-char column.
        RuleFor(request => request.IdempotencyKey)
            .Must(key => string.IsNullOrWhiteSpace(key)
                || key.Trim().Length <= 90)
            .WithMessage("Idempotency key must be at most 90 characters.");

        RuleFor(request => request.InvoiceId)
            .Must(id => id != Guid.Empty)
            .WithMessage("Invoice id is required.");
    }
}
