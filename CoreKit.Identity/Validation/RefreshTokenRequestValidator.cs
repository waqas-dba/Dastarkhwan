using CoreKit.Identity.Models;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates the shape of a refresh-token request. Rule lifted from
/// AuthService.RefreshAsync: the token is required (null/empty/whitespace fails).
/// Failures are mapped by AuthService to InvalidRefreshToken. Token rotation,
/// replay and family handling stay in AuthService/SessionIssuer verbatim.
/// </summary>
public sealed class RefreshTokenRequestValidator : AbstractValidator<RefreshTokenRequest>
{
    public RefreshTokenRequestValidator()
    {
        RuleFor(request => request.RefreshToken)
            .Must(token => !string.IsNullOrWhiteSpace(token))
            .WithMessage("A refresh token is required.");
    }
}
