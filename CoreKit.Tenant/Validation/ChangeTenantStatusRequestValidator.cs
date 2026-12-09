using FluentValidation;

namespace CoreKit.Tenant.Validation;

/// <summary>
/// Validates the shape of a tenant status-change request. The single rule
/// is lifted verbatim from TenantValidation.ValidateReason
/// (TenantValidation.MaxReasonLength, same message): an absent or
/// whitespace reason is valid (it cleans to null); a present reason's
/// trimmed length is capped. Whether the requested status transition is
/// legal is the lifecycle's business rule and stays in the service.
/// </summary>
public sealed class ChangeTenantStatusRequestValidator : AbstractValidator<ChangeTenantStatusRequest>
{
    public ChangeTenantStatusRequestValidator()
    {
        RuleFor(request => request.Reason)
            .Must(reason => reason is null || string.IsNullOrWhiteSpace(reason)
                || reason.Trim().Length <= TenantValidation.MaxReasonLength)
            .WithMessage($"The reason is too long (max {TenantValidation.MaxReasonLength} characters).");
    }
}
