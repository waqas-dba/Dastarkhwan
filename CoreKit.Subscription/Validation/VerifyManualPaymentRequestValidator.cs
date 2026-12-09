using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of a manual-payment verification request. Deliberately
/// rule-free: the request carries only an optional operator reason, which
/// SubscriptionService.VerifyPaymentAsync records through CleanReason (trimmed
/// and truncated at 500 characters) and has never rejected for shape. The
/// payment's review state is a business check and stays in the service
/// (subscription.payment_reviewed). The validator exists so the verification
/// operation executes through the same service-boundary validation point as
/// every other Subscription operation.
/// </summary>
public sealed class VerifyManualPaymentRequestValidator : AbstractValidator<VerifyManualPaymentRequest>
{
    public VerifyManualPaymentRequestValidator()
    {
    }
}
