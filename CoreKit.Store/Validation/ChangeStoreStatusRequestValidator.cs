using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a store status-change request. Deliberately
/// rule-free: the request carries only an optional operator Reason, and
/// StoreService.ChangeStatusAsync has never shape-checked it — the reason is
/// cleaned by CleanReason, which TRUNCATES at 500 characters rather than
/// rejecting, so there is no failure to lift. Whether a transition is legal
/// (the lifecycle graph) and the activation business-type gate are business
/// rules and stay in the service. The validator exists so the operation
/// executes through the same service-boundary validation point as every
/// other Store operation.
/// </summary>
public sealed class ChangeStoreStatusRequestValidator : AbstractValidator<ChangeStoreStatusRequest>
{
    public ChangeStoreStatusRequestValidator()
    {
    }
}
