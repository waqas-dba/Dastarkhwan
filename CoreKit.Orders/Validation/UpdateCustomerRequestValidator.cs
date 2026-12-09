using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Validates a staff customer edit (A-01, D-131). The single rule is lifted
/// verbatim from UpdateCustomerAsync: notes and preferences must each fit
/// 1000 chars, measured on the trimmed value that is stored. Runs at the
/// former check's position — after the permission guard, customer load and
/// suspended-tenant guard, before the concurrency-stamp check. Null clears
/// a field (D-131), so absence is never a failure here.
/// </summary>
public sealed class UpdateCustomerRequestValidator : AbstractValidator<UpdateCustomerRequest>
{
    public UpdateCustomerRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => (request.Notes?.Trim().Length ?? 0) <= 1000
                && (request.Preferences?.Trim().Length ?? 0) <= 1000)
            .WithMessage("Notes and preferences must each be at most 1000 characters.");
    }
}
