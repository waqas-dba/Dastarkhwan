using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a storefront theme draft save (completion
/// program, A5a): the WHOLE config must sit inside the allow-list —
/// delegated verbatim to <see cref="StorefrontThemeRules.Validate"/> in
/// Contracts, so the validator, the service and any future consumer can
/// never diverge on what a legal theme is. Anything outside the
/// vocabulary (an unknown template, a hex colour, an arbitrary CSS
/// class smuggled in as a section name) fails here as store.validation.
/// </summary>
public sealed class SaveStorefrontConfigDraftRequestValidator : AbstractValidator<SaveStorefrontConfigDraftRequest>
{
    public SaveStorefrontConfigDraftRequestValidator()
    {
        RuleFor(request => request.Config)
            .Must(config => StorefrontThemeRules.Validate(config) is null)
            .WithMessage((_, config) => StorefrontThemeRules.Validate(config) ?? string.Empty);
    }
}
