using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Services;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates the shape of a public (anonymous Website) order placement.
/// Rules lifted verbatim — checks, order and messages — from the
/// request-validation block of the creation funnel
/// (OrderService.CreateOrderAsync); this validator runs in
/// PlacePublicOrderAsync at exactly that block's position for the public
/// plane: AFTER the store/branch public resolution (an unknown store or
/// branch still answers the one identical orders.not_found first — the
/// ST-09 no-oracle discipline, audit S-5) and after order-code line
/// resolution, immediately before the funnel. Its failures surface as
/// orders.validation exactly as the funnel's did — they are request-shape
/// facts the customer supplied, not existence signals.
///
/// ExpectedTotal is REQUIRED (audit D-09): the total the customer saw
/// must be stated so the funnel's price_changed cross-check always runs;
/// it is still never trusted as a price input. The public request
/// has no discount fields by design (a customer can never self-discount),
/// so no discount rules exist here.
/// </summary>
public sealed class PublicOrderRequestValidator : AbstractValidator<PublicOrderRequest>
{
    public PublicOrderRequestValidator()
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

        RuleFor(request => request.CustomerName)
            .Must(name => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 160)
            .WithMessage("A customer name is required.");

        RuleFor(request => request.CustomerPhone)
            .Must(phone => OrdersPhone.Normalize(phone) is not null)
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

        RuleFor(request => request)
            .Must(request => request.OrderType != OrderType.Delivery
                || !string.IsNullOrWhiteSpace(request.DeliveryAddress))
            .WithMessage("A delivery address is required for a delivery order.");

        // Delivery coordinates (D-120): Store's branch-marker rules — both
        // or neither, latitude in [-90, 90], longitude in [-180, 180], never
        // the (0, 0) placeholder.
        RuleFor(request => request)
            .Must(request => !((request.DeliveryLatitude is null) != (request.DeliveryLongitude is null)
                || request.DeliveryLatitude is < -90m or > 90m
                || request.DeliveryLongitude is < -180m or > 180m
                || (request.DeliveryLatitude == 0m && request.DeliveryLongitude == 0m)))
            .WithMessage("Delivery latitude and longitude must be supplied together, in range, and not both zero.");

        // Length guards (ORD-17 F-6): the column maxima, measured on the
        // trimmed value that is stored — one shared message, as in the funnel.
        RuleFor(request => request.DeliveryAddress)
            .Must(address => (address?.Trim().Length ?? 0) <= 1000)
            .WithMessage("An order field exceeds its maximum length (delivery fields and notes 1000 characters, line notes 500).");

        RuleFor(request => request.DeliveryInstructions)
            .Must(instructions => (instructions?.Trim().Length ?? 0) <= 1000)
            .WithMessage("An order field exceeds its maximum length (delivery fields and notes 1000 characters, line notes 500).");

        RuleFor(request => request.Notes)
            .Must(notes => (notes?.Trim().Length ?? 0) <= 1000)
            .WithMessage("An order field exceeds its maximum length (delivery fields and notes 1000 characters, line notes 500).");

        RuleFor(request => request.Lines)
            .Must(lines => lines is null || lines.All(line => (line?.Notes?.Trim().Length ?? 0) <= 500))
            .WithMessage("An order field exceeds its maximum length (delivery fields and notes 1000 characters, line notes 500).");

        RuleFor(request => request.PaymentIntent)
            .Must(intent => intent is null || Enum.IsDefined(intent.Value))
            .WithMessage("A payment intent must be a defined payment intent.");

        // Public order-type allow-list (public-ordering program, audit
        // S4): the anonymous Website plane mints takeaway and delivery
        // orders ONLY. WalkIn is a staff counter sale and DineIn exists
        // only on a staff-opened table session (the QR plane); before
        // this rule both — and any undefined numeric value, e.g. 99 —
        // fell through the funnel's Takeaway legs and persisted with a
        // type the customer plane must never create. The funnel's
        // dine-in-session leg stays as defence in depth.
        RuleFor(request => request.OrderType)
            .Must(type => type is OrderType.Takeaway or OrderType.Delivery)
            .WithMessage("A public order must be a takeaway or delivery order.");
    }
}
