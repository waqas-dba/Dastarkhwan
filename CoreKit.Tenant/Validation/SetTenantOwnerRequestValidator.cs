using FluentValidation;

namespace CoreKit.Tenant.Validation;

/// <summary>
/// Validates the shape of a set-tenant-owner request. Deliberately
/// rule-free: the request carries only a boolean flag, and
/// TenantMembershipService.SetOwnerAsync has never shape-checked it —
/// every check around it (actor identified, no self-promotion,
/// owner-or-platform authority, last-owner protection) is authorization
/// or a business invariant and stays in the service. The validator
/// exists so the operation executes through the same service-boundary
/// validation point as every other Tenant operation.
/// </summary>
public sealed class SetTenantOwnerRequestValidator : AbstractValidator<SetTenantOwnerRequest>
{
    public SetTenantOwnerRequestValidator()
    {
    }
}
