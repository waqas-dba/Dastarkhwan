using CoreKit.Identity.Models;
using CoreKit.Identity.Security;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates the shape of a password-reset request. Rules lifted from
/// PasswordResetService.ResetAsync: the token is required and at most 200 characters
/// (PasswordResetService.MaxTokenLength), and the new password must satisfy
/// PasswordPolicy (without the account-email comparison, which only the service can
/// make once the token has identified the user — that check stays in the service).
/// Token-shape failures are mapped by the service to InvalidResetToken.
/// </summary>
public sealed class ResetPasswordRequestValidator : AbstractValidator<ResetPasswordRequest>
{
    /// <summary>Mirrors PasswordResetService.MaxTokenLength.</summary>
    public const int MaxTokenLength = 200;

    public ResetPasswordRequestValidator()
    {
        RuleFor(request => request.Token)
            .Must(token => !string.IsNullOrWhiteSpace(token))
            .WithMessage("A password reset token is required.")
            .Must(token => token is null || token.Trim().Length <= MaxTokenLength)
            .WithMessage("The password reset token is too long.");

        RuleFor(request => request.NewPassword)
            .Must(password => PasswordPolicy.Validate(password) is null)
            .WithMessage((request, password) => PasswordPolicy.Validate(password)!);
    }
}
