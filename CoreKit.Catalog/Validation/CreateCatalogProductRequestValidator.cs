using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a product creation. Every rule is lifted verbatim
/// from CatalogService.ValidateProduct (CatalogService.cs), which this
/// validator delegates to so the checks, their order and their messages can
/// never diverge: cleaned name required, at most 160; Urdu name at most 160;
/// description / Urdu description at most 2000; prep notes at most 1000;
/// image an absolute http/https URL of at most 500; base price under the
/// D-100 money standard (ValidateMoney); currency a three-letter code in the
/// platform's supported set. Name uniqueness is NOT a rule here — products
/// carry no name-uniqueness rule in the service either.
/// </summary>
public sealed class CreateCatalogProductRequestValidator : AbstractValidator<CreateCatalogProductRequest>
{
    public CreateCatalogProductRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateProduct(request.Name, request.NameUrdu,
                request.Description, request.DescriptionUrdu, request.ImageUrl,
                request.BasePrice, request.Currency, request.PrepNotes) is null)
            .WithMessage((request, _) => CatalogService.ValidateProduct(request.Name, request.NameUrdu,
                request.Description, request.DescriptionUrdu, request.ImageUrl,
                request.BasePrice, request.Currency, request.PrepNotes) ?? string.Empty);
    }
}
