using FluentValidation;

namespace CoreKit.Tenant.Validation;

/// <summary>
/// Validates the shape of a tenant-update request. The only property is
/// optional (a name that is not sent stays unchanged), so the name rules
/// apply only when a name is present — exactly as TenantService.
/// UpdateAsync previously applied TenantValidation.ValidateName
/// conditionally, with the same limit (TenantValidation.MaxNameLength)
/// and messages.
/// </summary>
public sealed class UpdateTenantRequestValidator : AbstractValidator<UpdateTenantRequest>
{
    public UpdateTenantRequestValidator()
    {
        When(request => request.Name is not null, () =>
        {
            RuleFor(request => request.Name)
                .Must(name => !string.IsNullOrEmpty(name?.Trim()))
                .WithMessage("A tenant name is required.")
                .Must(name => (name?.Trim().Length ?? 0) <= TenantValidation.MaxNameLength)
                .WithMessage($"The tenant name is too long (max {TenantValidation.MaxNameLength} characters).");
        });
    }
}
