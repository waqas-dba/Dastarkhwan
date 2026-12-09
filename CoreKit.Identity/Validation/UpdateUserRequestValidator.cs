using CoreKit.Identity.Models;
using CoreKit.Identity.Security;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates the shape of an administrator update-user request. Every property is
/// optional (absent stays unchanged), so each rule is conditional on the property
/// being present. Rules lifted from UserService.UpdateAsync: a present email is
/// always rejected (email is immutable after creation, with the service's exact
/// message); a present mobile must normalize via MobileValidator; a present display
/// name must satisfy DisplayNameValidator (empty clears it, which the helper
/// accepts); a present password must satisfy PasswordPolicy without the account-email
/// comparison — the service retains that comparison against the loaded user's email,
/// together with the mobile-conflict and self-deactivation checks.
/// </summary>
public sealed class UpdateUserRequestValidator : AbstractValidator<UpdateUserRequest>
{
    public UpdateUserRequestValidator()
    {
        RuleFor(request => request.Email)
            .Must(email => email is null)
            .WithMessage("The email address cannot be changed after account creation.");

        RuleFor(request => request.Mobile)
            .Must(mobile => mobile is null || MobileValidator.Normalize(mobile) is not null)
            .WithMessage("A valid mobile number is required.");

        RuleFor(request => request.DisplayName)
            .Must(name => DisplayNameValidator.Validate(name, out _) is null)
            .WithMessage((request, name) => DisplayNameValidator.Validate(name, out _)!.Message);

        RuleFor(request => request.Password)
            .Must(password => password is null || PasswordPolicy.Validate(password) is null)
            .WithMessage((request, password) => PasswordPolicy.Validate(password)!);
    }
}
