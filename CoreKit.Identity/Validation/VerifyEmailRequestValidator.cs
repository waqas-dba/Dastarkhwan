using CoreKit.Identity.Models;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates the shape of an email-verification request. Rule lifted from
/// EmailVerificationService.VerifyAsync: the token is required and at most 200
/// characters. Failures are mapped by the service to its singular InvalidToken
/// error, so no per-reason token failure is introduced.
/// </summary>
public sealed class VerifyEmailRequestValidator : AbstractValidator<VerifyEmailRequest>
{
    /// <summary>Mirrors the 200-character token bound in EmailVerificationService.VerifyAsync.</summary>
    public const int MaxTokenLength = 200;

    public VerifyEmailRequestValidator()
    {
        RuleFor(request => request.Token)
            .Must(token => !string.IsNullOrWhiteSpace(token))
            .WithMessage("A verification token is required.")
            .Must(token => token is null || token.Trim().Length <= MaxTokenLength)
            .WithMessage("The verification token is too long.");
    }
}
