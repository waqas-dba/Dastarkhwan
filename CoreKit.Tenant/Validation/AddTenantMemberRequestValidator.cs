using FluentValidation;

namespace CoreKit.Tenant.Validation;

/// <summary>
/// Validates the shape of an add-tenant-member request. The single rule
/// is lifted verbatim from TenantMembershipService.AddMemberAsync ("A
/// user id is required."), where it sat AFTER the ownership-authorization
/// block (actor identified, no self-promotion, owner-or-platform check);
/// the service still executes this validator at exactly that position —
/// only the shape operand migrated, every authorization operand stayed
/// in the service. Whether the user exists and is active is a directory
/// lookup and stays in the service.
/// </summary>
public sealed class AddTenantMemberRequestValidator : AbstractValidator<AddTenantMemberRequest>
{
    public AddTenantMemberRequestValidator()
    {
        RuleFor(request => request.UserId)
            .Must(userId => userId != Guid.Empty)
            .WithMessage("A user id is required.");
    }
}
