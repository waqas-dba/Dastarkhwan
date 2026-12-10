using CoreKit.Identity.Models;
using FluentValidation;

namespace CoreKit.Identity.Validation;

/// <summary>
/// Validates a self-service profile edit (D-146A): the display name obeys
/// the same DisplayNameValidator rule as registration and admin update
/// (trimmed, at most 200 characters, empty clears it).
/// </summary>
public sealed class UpdateProfileRequestValidator : AbstractValidator<UpdateProfileRequest>
{
    public UpdateProfileRequestValidator()
    {
        RuleFor(request => request.DisplayName)
            .Must(name => DisplayNameValidator.Validate(name, out _) is null)
            .WithMessage((request, name) => DisplayNameValidator.Validate(name, out _)!.Message);
    }
}
