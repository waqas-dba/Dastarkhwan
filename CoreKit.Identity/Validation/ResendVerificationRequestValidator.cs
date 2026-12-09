using CoreKit.Identity.Models;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates the shape of a resend-verification request. Rule lifted from
/// EmailVerificationService.ResendByEmailAsync, which accepted only a non-whitespace
/// email of at most EmailValidator.MaxLength characters; EmailValidator.IsValid
/// carries exactly that plus the plain-address format check. Failures are mapped by
/// the service to silent success, so the response never reveals registered emails.
/// </summary>
public sealed class ResendVerificationRequestValidator : AbstractValidator<ResendVerificationRequest>
{
    public ResendVerificationRequestValidator()
    {
        RuleFor(request => request.Email)
            .Must(email => EmailValidator.IsValid(email?.Trim()))
            .WithMessage("A valid email address is required.");
    }
}
