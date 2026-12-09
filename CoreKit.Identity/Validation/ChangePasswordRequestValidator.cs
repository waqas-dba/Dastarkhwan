using CoreKit.Identity.Models;
using CoreKit.Identity.Security;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates the shape of a self-service change-password request. Rules lifted from
/// AuthService.ChangePasswordAsync: the current password is required and at most
/// PasswordPolicy.MaxLength characters (longer input took the WrongCurrentPassword
/// path in the service, which is how the service maps current-password failures of
/// this validator); the new password must satisfy PasswordPolicy without the
/// account-email comparison (the service retains that comparison against the loaded
/// user's email) and must differ from the current password, with the service's exact
/// message. Current-password verification itself stays in the service.
/// </summary>
public sealed class ChangePasswordRequestValidator : AbstractValidator<ChangePasswordRequest>
{
    public ChangePasswordRequestValidator()
    {
        RuleFor(request => request.CurrentPassword)
            .Must(password => !string.IsNullOrEmpty(password))
            .WithMessage("The current password is required.")
            .Must(password => password is null || password.Length <= PasswordPolicy.MaxLength)
            .WithMessage($"The password must be at most {PasswordPolicy.MaxLength} characters long.");

        RuleFor(request => request.NewPassword)
            .Must(password => PasswordPolicy.Validate(password) is null)
            .WithMessage((request, password) => PasswordPolicy.Validate(password)!)
            .Must((request, password) => password is null || request.CurrentPassword is null
                || !string.Equals(password, request.CurrentPassword, StringComparison.Ordinal))
            .WithMessage("The new password must be different from the current one.");
    }
}
