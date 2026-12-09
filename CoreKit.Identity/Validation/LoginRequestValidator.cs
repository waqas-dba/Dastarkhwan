using CoreKit.Identity.Models;
using CoreKit.Identity.Security;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates the shape of a login request. Rules lifted from AuthService:
/// the identifier is required and at most 320 characters (EmailValidator.MaxLength /
/// AuthService.MaxEmailLength) and must be a valid email address (when it contains '@')
/// or a valid Pakistani mobile (MobileValidator, D-044); the password is required and
/// at most PasswordPolicy.MaxLength characters. The full password policy is NOT applied
/// here — login only checks that a password was presented within the hashing bound.
/// Failures are mapped by AuthService to InvalidCredentials, never to a field message.
/// </summary>
public sealed class LoginRequestValidator : AbstractValidator<LoginRequest>
{
    public LoginRequestValidator()
    {
        RuleFor(request => request.Email)
            .Must(identifier => !string.IsNullOrWhiteSpace(identifier))
            .WithMessage("A login identifier is required.")
            .Must(identifier => identifier is null || identifier.Trim().Length <= EmailValidator.MaxLength)
            .WithMessage("The login identifier is too long.")
            .Must(identifier => identifier is null
                || (identifier.Trim().Contains('@')
                    ? EmailValidator.IsValid(identifier.Trim())
                    : MobileValidator.Normalize(identifier) is not null))
            .WithMessage("A valid email address or mobile number is required.");

        RuleFor(request => request.Password)
            .Must(password => !string.IsNullOrEmpty(password))
            .WithMessage("A password is required.")
            .Must(password => password is null || password.Length <= PasswordPolicy.MaxLength)
            .WithMessage($"The password must be at most {PasswordPolicy.MaxLength} characters long.");
    }
}
