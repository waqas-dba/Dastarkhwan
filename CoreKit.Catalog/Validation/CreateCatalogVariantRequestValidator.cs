using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a variant creation. Delegates verbatim to
/// CatalogService.ValidateNamedPrice (Variants partial): cleaned name
/// required, at most 120; Urdu name at most 160; the ABSOLUTE price under
/// the D-100 money standard. The name-taken check stays in the service
/// (database check, catalog.duplicate_variant_name).
/// </summary>
public sealed class CreateCatalogVariantRequestValidator : AbstractValidator<CreateCatalogVariantRequest>
{
    public CreateCatalogVariantRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateNamedPrice(request.Name, request.NameUrdu, request.Price) is null)
            .WithMessage((request, _) => CatalogService.ValidateNamedPrice(request.Name, request.NameUrdu, request.Price) ?? string.Empty);
    }
}
