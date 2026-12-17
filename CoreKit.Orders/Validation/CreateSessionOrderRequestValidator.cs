using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using CoreKit.Orders.Services;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates the shape of a staff table-session order add (D-121, F5).
/// Rules lifted verbatim — checks, order and messages — from the
/// request-validation block of the creation funnel
/// (OrderService.CreateOrderAsync); this validator runs in
/// AddSessionOrderAsync at that block's position for the session plane
/// (after the create/discount guards, session resolution and state checks,
/// immediately before the funnel).
///
/// Deliberately ABSENT: customer name and phone rules. On this plane both
/// DEFAULT from the session row when the request omits them, so the values
/// that must validate are the defaulted ones — which only the funnel sees.
/// The funnel therefore RETAINS its name/phone legs (they are pass-through
/// on the other three planes, whose validators run the identical predicates
/// on the request itself). One consequence: on this plane a request failing
/// several checks at once reports the first REQUEST-shape failure here
/// before a defaulted name/phone failure in the funnel, where the funnel's
/// old single block reported name/phone first; single-failure behaviour —
/// everything the executed tests pin — is unchanged.
///
/// The session state checks (orders.session_not_open), the discount
/// permission guard and the B-03 approval tier stay in the service; the
/// discount SHAPE rules below mirror CreateStaffOrderRequestValidator's
/// (the D-124/B-04 triplet flows through the same funnel legs).
/// </summary>
public sealed class CreateSessionOrderRequestValidator : AbstractValidator<CreateSessionOrderRequest>
{
    public CreateSessionOrderRequestValidator()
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

        // S-06 (L4-05): 16-char entropy floor — see OrderPlacementLimits.
        RuleFor(request => request.IdempotencyKey)
            .Must(OrderPlacementLimits.IsValidIdempotencyKey)
            .WithMessage("An idempotency key of 16 to 120 characters is required.");

        // Length guards (ORD-17 F-6): notes and line notes, one shared
        // message, as in the funnel. (A session add carries no delivery
        // fields.)
        RuleFor(request => request.Notes)
            .Must(notes => (notes?.Trim().Length ?? 0) <= 1000)
            .WithMessage("An order field exceeds its maximum length (delivery fields and notes 1000 characters, line notes 500).");

        RuleFor(request => request.Lines)
            .Must(lines => lines is null || lines.All(line => (line?.Notes?.Trim().Length ?? 0) <= 500))
            .WithMessage("An order field exceeds its maximum length (delivery fields and notes 1000 characters, line notes 500).");

        RuleFor(request => request.DiscountType)
            .Must(type => Enum.IsDefined(type))
            .WithMessage("A discount type must be a defined discount type.");

        // Discount shape (D-118), as on the staff plane.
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
