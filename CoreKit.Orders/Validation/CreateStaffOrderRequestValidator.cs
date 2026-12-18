using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Services;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates the shape of a staff-plane order creation. Every rule is lifted
/// verbatim — checks, order and messages — from the request-validation block
/// of the creation funnel (OrderService.CreateOrderAsync), which all four
/// placement planes share; this validator runs in CreateStaffOrderAsync at
/// exactly the position that block ran for the staff plane (after the
/// permission/tenant/channel/discount-permission guards and branch
/// resolution, immediately before the funnel). The funnel keeps only the
/// legs no request validator can see: the customer name/phone legs (the
/// session plane validates SESSION-DEFAULTED values there) and the dine-in
/// session-link leg (funnel state, not request shape).
///
/// What stays in the service: the channel and dine-in-type refusals, the
/// orders.discount permission guard and the B-03 approval tier, branch
/// eligibility, the service-area check, Catalog pricing, the discount ≤
/// subtotal leg (needs the priced subtotal) and the ExpectedTotal-style
/// cross-checks — all business invariants. No price/total field is validated
/// (audit S-1): totals are composed server-side from Catalog's validator.
/// </summary>
public sealed class CreateStaffOrderRequestValidator : AbstractValidator<CreateStaffOrderRequest>
{
    public CreateStaffOrderRequestValidator()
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

        // Q-05 (L3-09): a WalkIn is a counter sale — the customer is
        // here now and handed the food now, so name/mobile are
        // OPTIONAL (blank reads "Counter guest", no phone invented).
        // Takeaway (collect later) and Delivery keep both mandatory:
        // staff must be able to reach that customer. A supplied value
        // still validates on every type.
        RuleFor(request => request)
            .Must(request => request.OrderType == OrderType.WalkIn
                ? (request.CustomerName?.Trim().Length ?? 0) <= 160
                : !string.IsNullOrWhiteSpace(request.CustomerName)
                    && request.CustomerName.Trim().Length <= 160)
            .WithMessage("A customer name is required.");

        RuleFor(request => request)
            .Must(request => request.OrderType == OrderType.WalkIn
                ? string.IsNullOrWhiteSpace(request.CustomerPhone)
                    || OrdersPhone.Normalize(request.CustomerPhone) is not null
                : OrdersPhone.Normalize(request.CustomerPhone) is not null)
            .WithMessage("A valid Pakistani mobile number is required.");

        // Q-05 (L3-09): WhatsApp + WalkIn is a contradiction — a
        // WhatsApp order arrives by message (collect/delivery later),
        // a walk-in is standing at the counter. Refuse the pair
        // plainly instead of corrupting type reporting.
        RuleFor(request => request)
            .Must(request => !(request.Channel == OrderChannel.WhatsApp
                && request.OrderType == OrderType.WalkIn))
            .WithMessage("A WhatsApp order cannot be a walk-in. Choose takeaway or delivery, or change how it came to counter / phone.");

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

        RuleFor(request => request.DiscountType)
            .Must(type => Enum.IsDefined(type))
            .WithMessage("A discount type must be a defined discount type.");

        RuleFor(request => request.PaymentIntent)
            .Must(intent => intent is null || Enum.IsDefined(intent.Value))
            .WithMessage("A payment intent must be a defined payment intent.");

        // Defined-value symmetry (public-ordering program, audit S4):
        // an undefined numeric OrderType (e.g. 99) fell through the
        // funnel's Takeaway legs and persisted. Every DEFINED type
        // stays shape-valid here — DineIn's refusal on this plane is
        // the service's session-link rule, not request shape, and
        // WalkIn is a legitimate staff counter sale. (Channel needs no
        // rule: the service's Staff/WhatsApp channel gate runs before
        // this validator and refuses every other value, defined or
        // not. The session/QR requests carry no OrderType at all —
        // the server sets DineIn — so no rule exists there.)
        RuleFor(request => request.OrderType)
            .Must(type => Enum.IsDefined(type))
            .WithMessage("An order type must be a defined order type.");

        // Discount shape (D-118): stray discount fields on a None type are
        // rejected rather than silently ignored; a real discount needs a
        // clean positive ≤ 2dp value (percent ≤ 100) and a reason ≤ 500.
        RuleFor(request => request)
            .Must(request => request.DiscountType != OrderDiscountType.None
                || (request.DiscountValue is null && string.IsNullOrWhiteSpace(request.DiscountReason)))
            .WithMessage("Discount value and reason require a discount type.")
            .When(request => Enum.IsDefined(request.DiscountType));

        RuleFor(request => request)
            .Must(request => request.DiscountType == OrderDiscountType.None
                || (request.DiscountValue is { } value && value > 0m
                    && OrdersMoney.Validate(value, "discount") is null
                    && (request.DiscountType != OrderDiscountType.Percent || value <= 100m)))
            .WithMessage("A discount requires a positive value with at most two decimal places (a percentage of at most 100).")
            .When(request => Enum.IsDefined(request.DiscountType));

        RuleFor(request => request)
            .Must(request => request.DiscountType == OrderDiscountType.None
                || (!string.IsNullOrWhiteSpace(request.DiscountReason)
                    && request.DiscountReason.Trim().Length <= 500))
            .WithMessage("A discount requires a reason of at most 500 characters.")
            .When(request => Enum.IsDefined(request.DiscountType));
    }
}
