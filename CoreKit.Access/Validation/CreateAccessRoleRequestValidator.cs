using FluentValidation;

namespace CoreKit.Access.Validation;

/// <summary>
/// Validates the shape of a role-creation request. The name and description
/// rules are lifted verbatim from AccessValidation.ValidateName /
/// ValidateDescription (AccessValidation.MaxNameLength /
/// MaxDescriptionLength, same messages, same order), which
/// AccessRoleService.CreateAsync previously called directly. Permission
/// entries are deliberately NOT checked here: AccessValidation.
/// ValidatePermissions fuses the empty-entry check with catalog-existence
/// and scope-allowance checks in a single pass, and splitting the shape
/// operand out would change which error surfaces first — so permissions
/// stay in the service (see SetAccessRolePermissionsRequestValidator).
/// </summary>
public sealed class CreateAccessRoleRequestValidator : AbstractValidator<CreateAccessRoleRequest>
{
    public CreateAccessRoleRequestValidator()
    {
        RuleFor(request => request.Name)
            .Must(name => !string.IsNullOrEmpty(name?.Trim()))
            .WithMessage("A role name is required.")
            .Must(name => (name?.Trim().Length ?? 0) <= AccessValidation.MaxNameLength)
            .WithMessage($"The role name is too long (max {AccessValidation.MaxNameLength} characters).");

        RuleFor(request => request.Description)
            .Must(description => description is null || string.IsNullOrWhiteSpace(description)
                || description.Trim().Length <= AccessValidation.MaxDescriptionLength)
            .WithMessage($"The description is too long (max {AccessValidation.MaxDescriptionLength} characters).");
    }
}
