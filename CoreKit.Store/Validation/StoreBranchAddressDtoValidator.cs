using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of an asserted branch address. Every rule is lifted
/// verbatim from StoreService.ValidateAddress (Branches partial), which this
/// validator delegates to so the messages and their order can never diverge:
/// country defaults to "PK" and must be a two-letter code; province, district,
/// city and street are required (STR-FR-010); every field is capped at its
/// column length (province/district/city 80, street 200, locality/building
/// 120, landmark 160, postal code 16). Used as a child validator by
/// CreateBranchRequestValidator and UpdateBranchAddressRequestValidator.
/// </summary>
public sealed class StoreBranchAddressDtoValidator : AbstractValidator<StoreBranchAddressDto>
{
    public StoreBranchAddressDtoValidator()
    {
        RuleFor(address => address)
            .Must(address => StoreService.ValidateAddress(address) is null)
            .WithMessage((address, _) => StoreService.ValidateAddress(address) ?? string.Empty);
    }
}
