using CoreKit.Orders.Contracts;
using CoreKit.Orders.Services;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates the shape of one order line, as the child validator of every
/// placement request (staff, public, session, dine-in). The quantity rule is
/// lifted verbatim from the creation funnel in OrderService.CreateOrderAsync:
/// a line quantity may not exceed OrderService.MaxLineQuantity (1,000 — the
/// D-115/N-17 cap Catalog's resolver enforces as MaxLineQuantity there).
///
/// The resolver's LOWER bound (quantity ≥ 1) is deliberately NOT lifted: it
/// lives in Catalog's ICatalogOrderValidator today, whose failure
/// (catalog.invalid_quantity) the funnel passes through as the placement
/// failure code, and that passthrough is pinned by an executed Orders test
/// (OrdersCreationTests.An_invalid_quantity_fails_with_the_validators_code).
/// Lifting it here would silently change that code to orders.validation.
/// Client prices/totals are never validated (audit S-1): a line carries no
/// price at all, and pricing stays Catalog's server-side authority.
///
/// S-06 (audit L4-05): a null line element ("lines":[null]) previously
/// PASSED validation (RuleForEach skips null elements, so this child
/// validator never saw one — the operative null rule now sits on each
/// parent placement validator) and reached the funnel's fingerprint,
/// which dereferences every line — a NullReferenceException 500 instead
/// of the plain orders.validation 400. Oversize modifier/code lists
/// and oversize order codes are now shape failures here, on every plane,
/// before any line is fingerprinted or priced. A null ModifierIds /
/// ModifierOrderCodes list still reads as "none chosen" (the funnel and
/// Catalog both coalesce it); only its size is capped. Every rule is
/// written against the line itself (never a property accessor) so a null
/// element fails the first rule instead of throwing inside the validator.
/// </summary>
public sealed class OrderLineRequestValidator : AbstractValidator<OrderLineRequest>
{
    public OrderLineRequestValidator()
    {
        RuleFor(line => line)
            .Must(line => line is not null)
            .WithMessage("An order line is missing.");

        RuleFor(line => line)
            .Must(line => line is null || line.Quantity <= OrderService.MaxLineQuantity)
            .WithMessage($"A line quantity may not exceed {OrderService.MaxLineQuantity}.");

        RuleFor(line => line)
            .Must(line => line is null
                || (line.ModifierIds?.Count ?? 0) <= OrderPlacementLimits.MaxModifiersPerLine)
            .WithMessage($"A line may choose at most {OrderPlacementLimits.MaxModifiersPerLine} add-ons.");

        RuleFor(line => line)
            .Must(line => line is null
                || (line.ModifierOrderCodes?.Count ?? 0) <= OrderPlacementLimits.MaxModifiersPerLine)
            .WithMessage($"A line may choose at most {OrderPlacementLimits.MaxModifiersPerLine} add-ons.");

        // Null/blank/oversize code entries are shape failures, not menu
        // facts: a real code is one the public menu minted, far under the
        // length cap. (On the QR plane this failure still collapses to
        // the one identical orders.not_found, as every validation failure
        // there does.)
        RuleFor(line => line)
            .Must(line => line is null || IsOrderCode(line.OrderCode, required: false))
            .WithMessage("An order code on a line is not valid.");

        RuleFor(line => line)
            .Must(line => line is null || IsOrderCode(line.VariantOrderCode, required: false))
            .WithMessage("An order code on a line is not valid.");

        RuleFor(line => line)
            .Must(line => line is null || line.ModifierOrderCodes is null
                || line.ModifierOrderCodes.All(code => IsOrderCode(code, required: true)))
            .WithMessage("An order code on a line is not valid.");
    }

    private static bool IsOrderCode(string? code, bool required)
        => code is null
            ? !required
            : code.Length <= OrderPlacementLimits.MaxOrderCodeLength
                && (!required || !string.IsNullOrWhiteSpace(code));
}
