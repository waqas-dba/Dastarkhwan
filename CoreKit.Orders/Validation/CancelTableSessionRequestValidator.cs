using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates a table-session cancellation (D-121, F5). The single rule is
/// lifted verbatim from CancelTableSessionAsync: a reason is required and
/// its trimmed length must fit the 500-char column. Runs at the former
/// check's position — after the permission guard, session load,
/// suspended-tenant guard, lazy expiry and the concurrency-stamp check,
/// before the session-state check. Whether the session MAY cancel (state,
/// live orders) stays in the service.
/// </summary>
public sealed class CancelTableSessionRequestValidator : AbstractValidator<CancelTableSessionRequest>
{
    public CancelTableSessionRequestValidator()
    {
        RuleFor(request => request.Reason)
            .Must(reason => !string.IsNullOrWhiteSpace(reason) && reason.Trim().Length <= 500)
            .WithMessage("A cancellation reason of at most 500 characters is required.");
    }
}
