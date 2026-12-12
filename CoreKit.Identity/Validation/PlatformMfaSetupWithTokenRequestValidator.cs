using CoreKit.Identity.Models;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>E-09: the setup-with-token request previously had no validator
/// (a D-135 exception). Shape only: nested platform credentials plus a
/// bounded enrollment token. Token validity stays in the service.</summary>
public sealed class PlatformMfaSetupWithTokenRequestValidator
    : AbstractValidator<PlatformMfaSetupWithTokenRequest>
{
    public PlatformMfaSetupWithTokenRequestValidator()
    {
        RuleFor(request => request.Auth)
            .NotNull().WithMessage("Platform credentials are required.")
            .SetValidator(new PlatformAuthRequestValidator());
        RuleFor(request => request.EnrollmentToken)
            .NotEmpty().MaximumLength(512)
            .WithMessage("An enrollment token is required.");
    }
}
