using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a store primary-location replace, delegating
/// to StoreService.ValidateLocation — the one marker rule set shared
/// with branch pins (STR-FR-011): both coordinates set, or both null
/// to clear; latitude −90..90; longitude −180..180; and never the
/// (0,0) placeholder.
/// </summary>
public sealed class UpdateStoreLocationRequestValidator : AbstractValidator<UpdateStoreLocationRequest>
{
    public UpdateStoreLocationRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => StoreService.ValidateLocation(request.Latitude, request.Longitude, "store") is null)
            .WithMessage((request, _) => StoreService.ValidateLocation(request.Latitude, request.Longitude, "store") ?? string.Empty);
    }
}
