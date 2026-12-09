using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a modifier creation. Delegates verbatim to
/// CatalogService.ValidateNamedPrice (Variants partial), applied to the
/// modifier's additive PriceDelta: cleaned name required, at most 120; Urdu
/// name at most 160; the delta under the D-100 money standard (≥ 0). The
/// name-taken check stays in the service (catalog.duplicate_modifier_name).
/// </summary>
public sealed class CreateCatalogModifierRequestValidator : AbstractValidator<CreateCatalogModifierRequest>
{
    public CreateCatalogModifierRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateNamedPrice(request.Name, request.NameUrdu, request.PriceDelta) is null)
            .WithMessage((request, _) => CatalogService.ValidateNamedPrice(request.Name, request.NameUrdu, request.PriceDelta) ?? string.Empty);
    }
}
