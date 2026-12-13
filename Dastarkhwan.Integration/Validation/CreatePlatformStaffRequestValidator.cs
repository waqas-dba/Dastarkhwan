using Dastarkhwan.Integration.Endpoints;
using FluentValidation;

namespace Dastarkhwan.Integration.Validation;

/// <summary>
/// Shape validation for Integration's own platform-staff create request
/// (T4-04). Presence rules only: email/mobile format and the password
/// policy stay with Identity's CreateUserRequestValidator on the create
/// leg, and role existence/subset are authorization/state checked in
/// the endpoint against Access — a validator must not turn
/// client-supplied role ids into trust. At least one role is required:
/// a member with no role is exactly the silent partial state T4-04
/// removes (the fragment endpoints remain for deliberate role-less
/// membership).
/// </summary>
public sealed class CreatePlatformStaffRequestValidator
    : AbstractValidator<PlatformStaffEndpointExtensions.CreatePlatformStaffRequest>
{
    public CreatePlatformStaffRequestValidator()
    {
        RuleFor(request => request.Email)
            .NotEmpty().WithMessage("An email address is required.");
        RuleFor(request => request.Mobile)
            .NotEmpty().WithMessage("A mobile number is required.");
        RuleFor(request => request.Password)
            .NotEmpty().WithMessage("A password is required.");
        RuleFor(request => request.RoleIds)
            .NotEmpty().WithMessage("Choose at least one role for this staff member.");
        RuleForEach(request => request.RoleIds)
            .NotEmpty().WithMessage("Choose at least one role for this staff member.");
    }
}
