using FluentValidation;

namespace CoreKit.Access.Validation;

/// <summary>
/// Validates the shape of a set-user-roles request. Deliberately rule-free:
/// AccessAssignmentService.SetRolesAsync has never rejected this request
/// for shape — it tolerates a null list, filters out empty role ids and
/// de-duplicates the rest, and the per-user role cap is an options-based
/// business conflict (AccessOptions.MaxRolesPerUser), not a shape rule.
/// The validator exists so the operation executes through the same
/// service-boundary validation point as every other Access operation.
/// </summary>
public sealed class SetAccessUserRolesRequestValidator : AbstractValidator<SetAccessUserRolesRequest>
{
    public SetAccessUserRolesRequestValidator()
    {
    }
}
