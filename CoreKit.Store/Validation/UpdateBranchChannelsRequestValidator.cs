using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a branch-channel configuration request.
/// Deliberately rule-free: the request is four booleans and
/// StoreService.UpdateBranchChannelsAsync has never shape-checked a value —
/// every combination is a legal desired configuration. What the operation
/// does check is business, and stays in the service verbatim: the
/// entitlement leg for each enable through StoreEntitlementGate
/// (store.channel_not_entitled) and the Closed-branch freeze. The validator
/// exists so the operation executes through the same service-boundary
/// validation point as every other Store operation.
/// </summary>
public sealed class UpdateBranchChannelsRequestValidator : AbstractValidator<UpdateBranchChannelsRequest>
{
    public UpdateBranchChannelsRequestValidator()
    {
    }
}
