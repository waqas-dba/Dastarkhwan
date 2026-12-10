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

        // Payment proof (D-1xx, completion program): optional — but when a
        // proof URL is supplied it must be URL-shaped and within the column
        // cap: either one of this API's own media URLs (the /media/upload
        // result, a same-origin path under /media/files/) or an absolute
        // http/https URL. Anything else (relative junk, other schemes such
        // as javascript:) is refused here rather than stored and later
        // rendered as a link in the operator's review queue.
        RuleFor(request => request.ProofUrl)
            .Must(IsAcceptableProofUrl)
            .WithMessage("Payment proof must be an uploaded media URL or an absolute http/https URL of at most 2048 characters.");
    }

    private static bool IsAcceptableProofUrl(string? proofUrl)
    {
        if (string.IsNullOrWhiteSpace(proofUrl)) return true;
        var value = proofUrl.Trim();
        if (value.Length > 2048) return false;
        if (value.Contains("..", StringComparison.Ordinal)) return false;
        if (value.StartsWith("/media/files/", StringComparison.Ordinal)) return true;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}
