using CoreKit.Orders.Contracts;
using CoreKit.Orders.Services;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates the shape of one order line, as the child validator of every
/// placement request (staff, public, session, dine-in). The single rule is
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
/// </summary>
public sealed class OrderLineRequestValidator : AbstractValidator<OrderLineRequest>
{
    public OrderLineRequestValidator()
    {
        RuleFor(line => line)
            .Must(line => line is null || line.Quantity <= OrderService.MaxLineQuantity)
            .WithMessage($"A line quantity may not exceed {OrderService.MaxLineQuantity}.");
    }
}
