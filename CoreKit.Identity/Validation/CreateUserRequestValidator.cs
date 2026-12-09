using CoreKit.Identity.Models;
using CoreKit.Identity.Security;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates the shape of an administrator create-user request. Rules lifted verbatim
/// from UserService.CreateAsync, in the same order and with the same messages, reusing
/// EmailValidator, MobileValidator, PasswordPolicy and DisplayNameValidator — the same
/// helpers the service called. Duplicate-account checks stay in the service.
/// </summary>
public sealed class CreateUserRequestValidator : AbstractValidator<CreateUserRequest>
{
    public CreateUserRequestValidator()
    {
        RuleFor(request => request.Email)
            .Must(email => EmailValidator.IsValid(email?.Trim()))
            .WithMessage("A valid email address is required.");

        RuleFor(request => request.Mobile)
            .Must(mobile => !string.IsNullOrWhiteSpace(mobile))
            .WithMessage("A mobile number is required.")
            .Must(mobile => MobileValidator.Normalize(mobile) is not null)
            .WithMessage("A valid mobile number is required.");

        RuleFor(request => request.Password)
            .Must((request, password) => PasswordPolicy.Validate(password, request.Email?.Trim()) is null)
            .WithMessage((request, password) => PasswordPolicy.Validate(password, request.Email?.Trim())!);

        RuleFor(request => request.DisplayName)
            .Must(name => DisplayNameValidator.Validate(name, out _) is null)
            .WithMessage((request, name) => DisplayNameValidator.Validate(name, out _)!.Message);
    }
}
