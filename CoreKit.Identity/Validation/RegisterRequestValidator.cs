using CoreKit.Identity.Models;
using CoreKit.Identity.Security;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>Validates the user-supplied shape of a public registration request.</summary>
public sealed class RegisterRequestValidator : AbstractValidator<RegisterRequest>
{
    public RegisterRequestValidator()
    {
        RuleFor(request => request.Email)
            .Must(email => EmailValidator.IsValid(email?.Trim()))
            .WithMessage("A valid email address is required.");

        RuleFor(request => request.Mobile)
            .Must(mobile => MobileValidator.Normalize(mobile) is not null)
            .WithMessage("A valid mobile number is required.");

        RuleFor(request => request.Password)
            .Must((request, password) => PasswordPolicy.Validate(password, request.Email?.Trim()) is null)
            .WithMessage((request, password) => PasswordPolicy.Validate(password, request.Email?.Trim())!);

        RuleFor(request => request.DisplayName)
            .Must(name => !string.IsNullOrWhiteSpace(name))
            .WithMessage("Your name is required.")
            .Must(name => name is null || name.Trim().Length <= DisplayNameValidator.MaxLength)
            .WithMessage($"The display name is too long (max {DisplayNameValidator.MaxLength} characters).");
    }
}
