using CoreKit.Identity.Models;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates the shape of a forgot-password request. Rule lifted from
/// PasswordResetService.RequestAsync, which accepted only a non-whitespace email
/// of at most EmailValidator.MaxLength characters; EmailValidator.IsValid carries
/// exactly that plus the plain-address format check the registration validator uses.
/// Failures are mapped by PasswordResetService to silent success, so the response
/// never reveals whether an account exists.
/// </summary>
public sealed class ForgotPasswordRequestValidator : AbstractValidator<ForgotPasswordRequest>
{
    public ForgotPasswordRequestValidator()
    {
        RuleFor(request => request.Email)
            .Must(email => EmailValidator.IsValid(email?.Trim()))
            .WithMessage("A valid email address is required.");
    }
}
