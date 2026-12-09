using FluentValidation;

namespace CoreKit.Access.Validation;

/// <summary>
/// Validates the shape of a set-role-permissions request. Deliberately
/// rule-free: neither field carries a migratable shape rule. The permission
/// list is checked by AccessValidation.ValidatePermissions inside
/// AccessRoleService.SetPermissionsAsync, where the empty-entry check is
/// fused into a single pass with catalog-existence and scope-allowance
/// checks — splitting the shape operand out would change which error
/// surfaces first, so the whole helper stays in the service. The
/// ConcurrencyStamp is checked by the service after the role load under
/// its own error code (access.concurrency_stamp_required). The validator
/// exists so the operation executes through the same service-boundary
/// validation point as every other Access operation.
/// </summary>
public sealed class SetAccessRolePermissionsRequestValidator : AbstractValidator<SetAccessRolePermissionsRequest>
{
    public SetAccessRolePermissionsRequestValidator()
    {
    }
}
