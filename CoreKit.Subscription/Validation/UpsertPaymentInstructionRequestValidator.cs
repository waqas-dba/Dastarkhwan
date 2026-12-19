using CoreKit.Subscription.Contracts;
using FluentValidation;

namespace CoreKit.Subscription.Validation;

/// <summary>
/// Validates the shape of a payment-instruction upsert. Rules lifted verbatim
/// from SubscriptionService.UpsertPaymentInstructionAsync
/// (SubscriptionPaymentInstructionOperations): account title required, trimmed
/// length at most 160; account number required, at most 64 — under the service's
/// single combined message. The payment-method vocabulary check is NOT here: it
/// precedes the shape check in the service, answers with its own
/// subscription.payment_method_not_allowed code, and stays there.
/// </summary>
public sealed class UpsertPaymentInstructionRequestValidator : AbstractValidator<UpsertPaymentInstructionRequest>
{
    private const string CombinedMessage =
        "An account title (up to 160 characters) and an account number (up to 64 characters) are required.";

    public UpsertPaymentInstructionRequestValidator()
    {
        RuleFor(request => request.AccountTitle)
            .Must((request, title) => IsCash(request)
                ? title is null || title.Trim().Length <= 160
                : !string.IsNullOrWhiteSpace(title) && title.Trim().Length <= 160)
            .WithMessage(CombinedMessage);

        RuleFor(request => request.AccountNumber)
            .Must((request, number) => IsCash(request)
                ? number is null || number.Trim().Length <= 64
                : !string.IsNullOrWhiteSpace(number) && number.Trim().Length <= 64)
            .WithMessage(CombinedMessage);
    }

    private static bool IsCash(UpsertPaymentInstructionRequest request)
        => string.Equals(request.Method?.Trim(), nameof(PaymentMethod.Cash), StringComparison.OrdinalIgnoreCase);
}
