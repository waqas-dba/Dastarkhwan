using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a branch status-change request. Deliberately
/// rule-free, on the same terms as ChangeStoreStatusRequestValidator: the
/// request carries only an optional operator Reason, which
/// StoreService.ChangeBranchStatusAsync never shape-checks (CleanReason
/// truncates at 500 characters rather than rejecting). The lifecycle graph
/// and the main-branch successor rule are business rules and stay in the
/// service. The validator exists so the operation executes through the same
/// service-boundary validation point as every other Store operation.
/// </summary>
public sealed class ChangeBranchStatusRequestValidator : AbstractValidator<ChangeBranchStatusRequest>
{
    public ChangeBranchStatusRequestValidator()
    {
    }
}
