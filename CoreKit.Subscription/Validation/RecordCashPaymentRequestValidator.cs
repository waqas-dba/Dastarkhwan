using CoreKit.Subscription.Contracts;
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
    public RecordCashPaymentRequestValidator()
    {
        RuleFor(request => request.Amount)
            .Must(amount => amount > 0m)
            .WithMessage("A positive amount is required.");

        RuleFor(request => request.InvoiceId)
            .Must(id => id != Guid.Empty)
            .WithMessage("Invoice id is required.");
    }
}
