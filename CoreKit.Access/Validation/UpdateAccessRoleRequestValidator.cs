using FluentValidation;

namespace CoreKit.Access.Validation;

/// <summary>
/// Validates the shape of a role-update request. Every property is optional
/// (a property that is not sent stays unchanged), so the name and
/// description rules apply only when the property is present — exactly as
/// AccessRoleService.UpdateAsync previously applied
/// AccessValidation.ValidateName / ValidateDescription conditionally, with
/// the same limits (AccessValidation.MaxNameLength /
/// MaxDescriptionLength) and messages. An empty description is valid: it
/// clears the description. The ConcurrencyStamp is deliberately NOT
/// checked here: the service checks it only after loading the role (a
/// missing role still answers NotFound first) and reports it under its
/// own error code (access.concurrency_stamp_required), so that check is
/// retained verbatim in the service.
/// </summary>
public sealed class UpdateAccessRoleRequestValidator : AbstractValidator<UpdateAccessRoleRequest>
{
    public UpdateAccessRoleRequestValidator()
    {
        When(request => request.Name is not null, () =>
        {
            RuleFor(request => request.Name)
                .Must(name => !string.IsNullOrEmpty(name?.Trim()))
                .WithMessage("A role name is required.")
                .Must(name => (name?.Trim().Length ?? 0) <= AccessValidation.MaxNameLength)
                .WithMessage($"The role name is too long (max {AccessValidation.MaxNameLength} characters).");
        });

        When(request => request.Description is not null, () =>
        {
            RuleFor(request => request.Description)
                .Must(description => description is null || string.IsNullOrWhiteSpace(description)
                    || description.Trim().Length <= AccessValidation.MaxDescriptionLength)
                .WithMessage($"The description is too long (max {AccessValidation.MaxDescriptionLength} characters).");
        });
    }
}
