using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Rule-free by design. AssignOrderRiderRequest carries a single optional
/// field — RiderUserId, where null UNASSIGNS — and the service has never
/// had a shape rule for it: whether a named rider may be assigned is
/// tenant-membership truth (the IOrdersStaffMembershipChecker port,
/// answering orders.rider_not_member), and whether the order may gain a
/// rider is order state (Delivery type, non-terminal) — both business
/// checks in AssignRiderAsync, never validator concerns. This validator
/// exists so the request type is covered by the module's validator
/// inventory; it is deliberately NOT executed by the service.
/// </summary>
public sealed class AssignOrderRiderRequestValidator : AbstractValidator<AssignOrderRiderRequest>
{
    public AssignOrderRiderRequestValidator()
    {
        // No rules — see the class summary.
    }
}
