using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a branch-location replace. The single rule is
/// lifted verbatim from StoreService.UpdateBranchLocationAsync, delegating
/// to StoreService.ValidateLocation (STR-FR-011): both coordinates set, or
/// both null to clear; latitude −90..90; longitude −180..180; and never the
/// (0,0) placeholder.
/// </summary>
public sealed class UpdateBranchLocationRequestValidator : AbstractValidator<UpdateBranchLocationRequest>
{
    public UpdateBranchLocationRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => StoreService.ValidateLocation(request.Latitude, request.Longitude) is null)
            .WithMessage((request, _) => StoreService.ValidateLocation(request.Latitude, request.Longitude) ?? string.Empty);
    }
}
