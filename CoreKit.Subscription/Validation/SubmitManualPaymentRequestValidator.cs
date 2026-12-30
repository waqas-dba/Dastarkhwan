using CoreKit.Shared;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Services;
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

    public SubmitManualPaymentRequestValidator(SubscriptionOptions? options = null)
    {
        // Plan/billing Phase 4 amount bound: the D-100 money standard
        // the plan validators already apply — at most two decimal
        // places (the numeric(18,2) column would otherwise ROUND a
        // third decimal silently, so the stored amount would differ
        // from the amount the tenant submitted and fingerprinted)
        // and at most the configured maximum price. Rejected, never
        // rounded or clamped. Partial/over amounts stay submittable
        // (MVP-05): this bounds the shape, not the bill comparison.
        var maxAmount = options?.MaxSubscriptionPrice
            ?? new SubscriptionOptions().MaxSubscriptionPrice;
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

        RuleFor(request => request.Amount)
            .Must(amount => amount == decimal.Round(amount, 2)
                && amount <= maxAmount)
            .WithMessage("Amount must have at most two decimal places and not exceed the maximum payable amount.");

        RuleFor(request => request.InvoiceId)
            .Must(id => id != Guid.Empty)
            .WithMessage("Invoice id is required.");

        // Payment proof (D-1xx, completion program): optional — but when a
        // proof URL is supplied it must be this API's strict media shape;
        // the service additionally binds the scope segment to the caller
        // tenant (B-09). External URLs are refused.
        // Pay Bill (owner 2026-12-30): sender name + mobile are
        // REQUIRED so the operator can match the money in the
        // account. Mobile uses the one shared Pakistani rule
        // (03…/923…/+923…); the service stores it normalized.
        RuleFor(request => request.SenderName)
            .Must(name => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 160)
            .WithMessage("Sender name is required (the name on the bank account or wallet the money was sent from).");

        RuleFor(request => request.SenderMobile)
            .Must(mobile => PhoneNumbers.Normalize(mobile) is not null)
            .WithMessage("Sender mobile number is required — use a Pakistani mobile number, like 0300 1234567.");

        RuleFor(request => request.ProofUrl)
            .Must(url => IsAcceptableProofUrl(url))
            .WithMessage("Payment proof must be this tenant's uploaded media URL.");
    }

    internal static bool IsAcceptableProofUrl(string? proofUrl, Guid? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(proofUrl)) return true;
        var value = proofUrl.Trim();
        if (value.Length > 2048) return false;
        var parts = value.Split('/');
        if (parts.Length != 5 || parts[0].Length != 0 || parts[1] != "media" || parts[2] != "files") return false;
        if (!Guid.TryParseExact(parts[3], "N", out var scope) || scope == Guid.Empty) return false;
        if (tenantId is { } own && scope != own) return false;
        var dot = parts[4].LastIndexOf('.');
        if (dot <= 0 || !Guid.TryParseExact(parts[4][..dot], "N", out var fileId) || fileId == Guid.Empty) return false;
        return parts[4][(dot + 1)..].ToLowerInvariant() is "jpg" or "png" or "webp" or "pdf";
    }
}
