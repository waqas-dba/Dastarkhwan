using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a product creation. Every rule is lifted verbatim
/// from CatalogService.ValidateProduct (CatalogService.cs), which this
/// validator delegates to so the checks, their order and their messages can
/// never diverge: cleaned name required, at most 160;
/// description at most 100; prep notes at most 1000;
/// image an absolute http/https URL of at most 500; base price under the
/// D-100 money standard (ValidateMoney); the product discount's shape
/// (ValidateDiscount: enabled needs type + value above zero, percentage
/// at most 100); currency a three-letter code in the
/// platform's supported set. Name uniqueness is NOT a rule here — products
/// carry no name-uniqueness rule in the service either.
/// </summary>
public sealed class CreateCatalogProductRequestValidator : AbstractValidator<CreateCatalogProductRequest>
{
    public CreateCatalogProductRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateProduct(request.Name, request.Description, request.ImageUrl,
                request.BasePrice, request.Currency, request.PrepNotes,
                request.DiscountEnabled, request.DiscountType, request.DiscountValue,
                request.IsDeal, request.DealComponents) is null)
            .WithMessage((request, _) => CatalogService.ValidateProduct(request.Name, request.Description, request.ImageUrl,
                request.BasePrice, request.Currency, request.PrepNotes,
                request.DiscountEnabled, request.DiscountType, request.DiscountValue,
                request.IsDeal, request.DealComponents) ?? string.Empty);
    }
}
