using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a branch-address replace. Rules lifted verbatim
/// from StoreService.UpdateBranchAddressAsync: the address block is required
/// (the service's own null guard answers the same message before store
/// resolution; this rule keeps the validator correct standalone), and the
/// asserted address must satisfy the STR-FR-010 required set and column caps
/// (StoreBranchAddressDtoValidator, delegating to StoreService.ValidateAddress).
/// </summary>
public sealed class UpdateBranchAddressRequestValidator : AbstractValidator<UpdateBranchAddressRequest>
{
    public UpdateBranchAddressRequestValidator()
    {
        RuleFor(request => request.Address)
            .Must(address => address is not null)
            .WithMessage("Branch address details are required.");

        When(request => request.Address is not null, () =>
        {
            RuleFor(request => request.Address)
                .SetValidator(new StoreBranchAddressDtoValidator());
        });
    }
}
