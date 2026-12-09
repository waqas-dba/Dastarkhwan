using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a branch payment-methods update. Deliberately
/// rule-free: the request is three booleans, and
/// StoreService.UpdateBranchPaymentMethodsAsync states the non-rule
/// explicitly — every combination is legal, including all three off. The
/// Closed-branch freeze stays in the service. The validator exists so the
/// operation executes through the same service-boundary validation point
/// as every other Store operation.
/// </summary>
public sealed class UpdateBranchPaymentMethodsRequestValidator : AbstractValidator<UpdateBranchPaymentMethodsRequest>
{
    public UpdateBranchPaymentMethodsRequestValidator()
    {
    }
}
