using CoreKit.Orders.Contracts;
using FluentValidation;

namespace CoreKit.Orders.Validation;

/// <summary>
/// Rule-free by design. AssignSessionWaiterRequest carries a single
/// optional field — WaiterUserId, where null UNASSIGNS — and the service
/// has never had a shape rule for it: whether a named waiter may serve is
/// tenant-membership truth (the IOrdersStaffMembershipChecker port,
/// answering orders.waiter_not_member), and whether the session may be
/// reassigned at all is session state — both business checks in
/// AssignSessionWaiterAsync, never validator concerns. This validator
/// exists so the request type is covered by the module's validator
/// inventory; it is deliberately NOT executed by the service.
/// </summary>
public sealed class AssignSessionWaiterRequestValidator : AbstractValidator<AssignSessionWaiterRequest>
{
    public AssignSessionWaiterRequestValidator()
    {
        // No rules — see the class summary.
    }
}
