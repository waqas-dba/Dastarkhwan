using CoreKit.Orders.Contracts;
using CoreKit.Orders.Domain;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates the customer defaults on a table-session open (D-121, F5).
/// Rules lifted verbatim from OpenTableSessionAsync, in the order the
/// service checks them: a SUPPLIED phone must normalize via OrdersPhone
/// (the order-phone rule — an absent phone is fine, the session simply has
/// no phone default), and a supplied name must fit the 160-char column
/// (the service's check is length-only — a blank name is stored as null —
/// and its message is the funnel's name message, kept verbatim). Runs in
/// OpenTableSessionAsync after branch resolution, before the waiter
/// membership check, exactly where those checks ran. Waiter membership,
/// dine-in eligibility and the one-live-session rule stay in the service.
/// </summary>
public sealed class OpenTableSessionRequestValidator : AbstractValidator<OpenTableSessionRequest>
{
    public OpenTableSessionRequestValidator()
    {
        RuleFor(request => request.CustomerPhone)
            .Must(phone => string.IsNullOrWhiteSpace(phone) || OrdersPhone.Normalize(phone) is not null)
            .WithMessage("A valid Pakistani mobile number is required.");

        RuleFor(request => request.CustomerName)
            .Must(name => (name?.Trim().Length ?? 0) <= 160)
            .WithMessage("A customer name is required.");
    }
}
