using CoreKit.Identity.Security;
using CoreKit.Identity.Validation;
using Dastarkhwan.Integration.Endpoints;
using FluentValidation;

namespace Dastarkhwan.Integration.Validation;

/// <summary>
/// Shape validation for Integration's own platform-staff create request
/// (T4-04, format rules added per 01 §4.12). The identity format rules —
/// plain dotted-host email, Pakistani mobile, display name ≤200, and
/// the password policy (length/common-password/not-the-email) — are
/// checked here with Identity's own helpers and messages, so malformed
/// input fails early as one coded validation.failed before role/account
/// work, instead of surfacing late from CreateUserRequestValidator on
/// the create leg (which still re-checks authoritatively). Note the
/// password is shape-checked even on the roll-forward leg where an
/// existing account's password is not reset: the form collects one
/// either way, and a policy-valid value keeps both legs identical.
/// Role existence/subset stay authorization/state checks in the
/// endpoint against Access — a validator must not turn client-supplied
/// role ids into trust. At least one role is required: a member with no
/// role is exactly the silent partial state T4-04 removes (the fragment
/// endpoints remain for deliberate role-less membership).
/// </summary>
public sealed class CreatePlatformStaffRequestValidator
    : AbstractValidator<PlatformStaffEndpointExtensions.CreatePlatformStaffRequest>
{
    public CreatePlatformStaffRequestValidator()
    {
        RuleFor(request => request.Email)
            .Must(email => EmailValidator.IsValid(email?.Trim()))
            .WithMessage("A valid email address is required.");
        RuleFor(request => request.Mobile)
            .Must(mobile => MobileValidator.Normalize(mobile) is not null)
            .WithMessage("A valid mobile number is required.");
        RuleFor(request => request.DisplayName)
            .Must(name => DisplayNameValidator.Validate(name, out _) is null)
            .WithMessage((request, name) => DisplayNameValidator.Validate(name, out _)!.Message);
        RuleFor(request => request.Password)
            .Must((request, password) => PasswordPolicy.Validate(password, request.Email?.Trim()) is null)
            .WithMessage((request, password) => PasswordPolicy.Validate(password, request.Email?.Trim())!);
        RuleFor(request => request.RoleIds)
            .NotEmpty().WithMessage("Choose at least one role for this staff member.");
        RuleForEach(request => request.RoleIds)
            .NotEmpty().WithMessage("Choose at least one role for this staff member.");
    }
}
