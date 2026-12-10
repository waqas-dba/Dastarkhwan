using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a store-branding replace: logo and cover, when
/// present, must each be an absolute https URL or one of the platform's own
/// uploaded media URLs ("/media/files/…", D-146B) of at most 500 characters
/// (StoreService.IsAcceptableBrandingUrl — a null value is valid, it clears
/// the reference), under the service's single message.
/// </summary>
public sealed class UpdateStoreBrandingRequestValidator : AbstractValidator<UpdateStoreBrandingRequest>
{
    public UpdateStoreBrandingRequestValidator()
    {
        RuleFor(request => request.LogoUrl)
            .Must(url => StoreService.IsAcceptableBrandingUrl(url))
            .WithMessage("Logo and cover must be uploaded pictures or absolute https URLs.");

        RuleFor(request => request.CoverUrl)
            .Must(url => StoreService.IsAcceptableBrandingUrl(url))
            .WithMessage("Logo and cover must be uploaded pictures or absolute https URLs.");
    }
}
