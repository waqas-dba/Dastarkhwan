using CoreKit.Identity.Models;
using CoreKit.Identity.Security;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates the shape of a platform-auth request. PlatformAuthService authenticates
/// through AuthService.LoginAsync with a LoginRequest built from these fields, so the
/// rules mirror LoginRequestValidator for the two credential fields: a valid email
/// address (EmailValidator) and a presented password of at most
/// PasswordPolicy.MaxLength characters. The TOTP code is optional at this boundary
/// (enrollment-begin does not use it) and carries no prior shape check, so it is not
/// constrained here; MFA verification itself stays in PlatformAuthService verbatim.
/// Failures are mapped by PlatformAuthService to InvalidCredentials.
/// </summary>
public sealed class PlatformAuthRequestValidator : AbstractValidator<PlatformAuthRequest>
{
    public PlatformAuthRequestValidator()
    {
        RuleFor(request => request.Email)
            .Must(email => EmailValidator.IsValid(email?.Trim()))
            .WithMessage("A valid email address is required.");

        RuleFor(request => request.Password)
            .Must(password => !string.IsNullOrEmpty(password))
            .WithMessage("A password is required.")
            .Must(password => password is null || password.Length <= PasswordPolicy.MaxLength)
            .WithMessage($"The password must be at most {PasswordPolicy.MaxLength} characters long.");
    }
}
