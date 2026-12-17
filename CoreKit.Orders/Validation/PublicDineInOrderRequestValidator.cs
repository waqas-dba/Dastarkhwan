using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Services;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates the shape of a customer dine-in order placed by table-QR scan
/// (D-121, F5). Rules lifted verbatim — checks, order and messages — from
/// the request-validation block of the creation funnel
/// (OrderService.CreateOrderAsync); this validator runs in
/// PlacePublicDineInOrderAsync at that block's position for the QR plane:
/// after the oracle-free token resolution, the open-session lookup and
/// order-code line resolution, immediately before the funnel.
///
/// ORACLE-FREE (audit S-5): on this plane EVERY placement failure except
/// orders.price_changed / orders.idempotency_conflict collapses to the one
/// identical orders.not_found — including orders.validation. The service
/// maps this validator's failure through that same collapse, so no
/// per-field message ever reaches the anonymous caller, exactly as when
/// the funnel produced the failure. The Token carries NO rule: it is the
/// plane's credential, resolved (never shape-validated) through Store's
/// ITableContextResolver. ExpectedTotal is REQUIRED (audit D-09) so the funnel's
/// price_changed cross-check always runs.
/// </summary>
public sealed class PublicDineInOrderRequestValidator : AbstractValidator<PublicDineInOrderRequest>
{
    public PublicDineInOrderRequestValidator()
    {
        RuleFor(request => request.Lines)
            .Must(lines => lines is not null && lines.Count > 0)
            .WithMessage("An order needs at least one line.");

        RuleFor(request => request.Lines)
            .Must(lines => lines is null || lines.Count <= OrderService.MaxOrderLines)
            .WithMessage($"An order may contain at most {OrderService.MaxOrderLines} lines.");

        // S-06 (L4-05): a null line element must fail here — FluentValidation's
        // RuleForEach skips null elements, so the child validator never sees
        // one, and the funnel's fingerprint dereferences every line (the
        // former 500). Plain shape failure, like every rule above.
        RuleFor(request => request.Lines)
            .Must(lines => lines is null || lines.All(line => line is not null))
            .WithMessage("An order line is missing.");

        RuleForEach(request => request.Lines)
            .SetValidator(new OrderLineRequestValidator());

        // E-02 (owner default): guest identity at the table is
        // OPTIONAL — the first send succeeds with no name and no
        // mobile, and either may be given alone. What IS supplied
        // must still be usable: a name must fit, a phone must be a
        // valid Pakistani mobile (a mistyped number is refused here
        // rather than silently dropped, so the guest can fix or
        // clear it).
        RuleFor(request => request.CustomerName)
            .Must(name => string.IsNullOrWhiteSpace(name) || name.Trim().Length <= 160)
            .WithMessage("A customer name is required.");

        RuleFor(request => request.CustomerPhone)
            .Must(phone => string.IsNullOrWhiteSpace(phone)
                || OrdersPhone.Normalize(phone) is not null)
            .WithMessage("A valid Pakistani mobile number is required.");

        // D-09: the customer-stated total is mandatory on the public
        // planes — without it a price change between menu view and
        // placement would silently charge the new total.
        RuleFor(request => request.ExpectedTotal)
            .Must(total => total is not null && total.Value >= 0
                && decimal.Round(total.Value, 2) == total.Value)
            .WithMessage("The expected total the customer saw is required.");

        // S-06 (L4-05): 16-char entropy floor — see OrderPlacementLimits.
        RuleFor(request => request.IdempotencyKey)
            .Must(OrderPlacementLimits.IsValidIdempotencyKey)
            .WithMessage("An idempotency key of 16 to 120 characters is required.");

        // Length guards (ORD-17 F-6): notes and line notes, one shared
        // message, as in the funnel. (A dine-in add carries no delivery
        // fields.)
        RuleFor(request => request.Notes)
            .Must(notes => (notes?.Trim().Length ?? 0) <= 1000)
            .WithMessage("An order field exceeds its maximum length (delivery fields and notes 1000 characters, line notes 500).");

        RuleFor(request => request.Lines)
            .Must(lines => lines is null || lines.All(line => (line?.Notes?.Trim().Length ?? 0) <= 500))
            .WithMessage("An order field exceeds its maximum length (delivery fields and notes 1000 characters, line notes 500).");
    }
}
