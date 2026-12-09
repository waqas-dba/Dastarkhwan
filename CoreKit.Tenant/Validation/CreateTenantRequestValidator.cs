using FluentValidation;

namespace CoreKit.Tenant.Validation;

/// <summary>
/// Validates the shape of a tenant-creation request. The name rules are
/// lifted verbatim from TenantValidation.ValidateName
/// (TenantValidation.MaxNameLength, same messages), and the owner rule
/// lifts TenantService.CreateAsync's empty-owner check ("The owner user
/// id is not valid."), which followed the name check in the same order.
/// An absent owner is valid (the owner is optional). Whether the owner
/// user exists and is active is a directory lookup and stays in the
/// service; tenant-name uniqueness stays in the service and the database
/// exactly as before — this validator contains no ownership or identity
/// logic, and it does not address the known name-uniqueness race (no DB
/// constraint), which is out of scope for FluentValidation.
/// </summary>
public sealed class CreateTenantRequestValidator : AbstractValidator<CreateTenantRequest>
{
    public CreateTenantRequestValidator()
    {
        RuleFor(request => request.Name)
            .Must(name => !string.IsNullOrEmpty(name?.Trim()))
            .WithMessage("A tenant name is required.")
            .Must(name => (name?.Trim().Length ?? 0) <= TenantValidation.MaxNameLength)
            .WithMessage($"The tenant name is too long (max {TenantValidation.MaxNameLength} characters).");

        When(request => request.OwnerUserId is not null, () =>
        {
            RuleFor(request => request.OwnerUserId)
                .Must(ownerUserId => ownerUserId != Guid.Empty)
                .WithMessage("The owner user id is not valid.");
        });
    }
}
