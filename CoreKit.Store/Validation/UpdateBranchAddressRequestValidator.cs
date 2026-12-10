using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a branch-address replace. D-146A: a null or
/// all-empty address is the explicit clear and is valid; an asserted
/// address must satisfy the STR-FR-010 required set and column caps
/// (StoreBranchAddressDtoValidator, delegating to StoreService.ValidateAddress).
/// </summary>
public sealed class UpdateBranchAddressRequestValidator : AbstractValidator<UpdateBranchAddressRequest>
{
    public UpdateBranchAddressRequestValidator()
    {
        RuleFor(request => request.Address)
            .Must(address => address is null || StoreService.ValidateAddress(address) is null)
            .WithMessage((request, address) =>
                address is null ? string.Empty : StoreService.ValidateAddress(address) ?? string.Empty);
    }
}
