using CoreKit.Identity.Validation;
using Dastarkhwan.Integration.Endpoints;
using FluentValidation;

namespace Dastarkhwan.Integration.Validation;

/// <summary>
/// Shape validation for Integration's own employee create/update requests
/// (01 §4.12): the identity format rules (display name required ≤200,
/// plain dotted-host email ≤320, Pakistani mobile) checked EARLY at the
/// endpoint — before branch/role/seat work — with the same messages the
/// EmployeeAccountProvisioner answers, so a malformed contact fails as
/// one coded validation.failed instead of surfacing late from deeper
/// services. The provisioner re-checks authoritatively; conflict and
/// account-state rules stay there. Employees have no password at
/// create (activation link sets it), so no password rule applies here.
/// </summary>
public sealed class CreateEmployeeRequestValidator
    : AbstractValidator<EmployeeEndpointExtensions.CreateEmployeeRequest>
{
    public CreateEmployeeRequestValidator()
    {
        // Distinct messages per failure (L5): a too-long name must not
        // answer "name is required".
        RuleFor(request => request.DisplayName)
            .Must(name => !string.IsNullOrWhiteSpace(name))
            .WithMessage("The employee name is required.")
            .Must(name => name is null
                || name.Trim().Length <= DisplayNameValidator.MaxLength)
            .WithMessage(
                $"The employee name is too long (max {DisplayNameValidator.MaxLength} characters).");
        RuleFor(request => request.Email)
            .Must(email => EmailValidator.IsValid(email?.Trim()))
            .WithMessage("A valid email address is required.");
        RuleFor(request => request.Mobile)
            .Must(mobile => MobileValidator.Normalize(mobile) is not null)
            .WithMessage("A valid mobile number is required.");
        RuleFor(request => request.BranchId)
            .NotEmpty().WithMessage("A branch and a role are required.");
        RuleFor(request => request.RoleId)
            .NotEmpty().WithMessage("A branch and a role are required.");
    }
}

/// <summary>Employee update shape: each field is optional, but a field
/// that is sent must be well-formed (same identity rules as create).
/// Sending neither field is refused by the endpoint itself.</summary>
public sealed class UpdateEmployeeRequestValidator
    : AbstractValidator<EmployeeEndpointExtensions.UpdateEmployeeRequest>
{
    public UpdateEmployeeRequestValidator()
    {
        RuleFor(request => request.DisplayName)
            .Must(name => name is null || !string.IsNullOrWhiteSpace(name))
            .WithMessage("The employee name is required.")
            .Must(name => name is null
                || name.Trim().Length <= DisplayNameValidator.MaxLength)
            .WithMessage(
                $"The employee name is too long (max {DisplayNameValidator.MaxLength} characters).");
        RuleFor(request => request.Mobile)
            .Must(mobile => mobile is null
                || MobileValidator.Normalize(mobile) is not null)
            .WithMessage("A valid mobile number is required.");
    }
}
