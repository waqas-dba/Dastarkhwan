using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a store-branding replace. Rules lifted verbatim
/// from StoreService.UpdateBrandingAsync: logo and cover, when present, must
/// each be an absolute http or https URL of at most 500 characters
/// (StoreService.IsAbsoluteHttpUrl — a null value is valid, it clears the
/// reference), under the service's single message.
/// </summary>
public sealed class UpdateStoreBrandingRequestValidator : AbstractValidator<UpdateStoreBrandingRequest>
{
    public UpdateStoreBrandingRequestValidator()
    {
        RuleFor(request => request.LogoUrl)
            .Must(url => StoreService.IsAbsoluteHttpUrl(url))
            .WithMessage("Logo and cover must be absolute http or https URLs.");

        RuleFor(request => request.CoverUrl)
            .Must(url => StoreService.IsAbsoluteHttpUrl(url))
            .WithMessage("Logo and cover must be absolute http or https URLs.");
    }
}
