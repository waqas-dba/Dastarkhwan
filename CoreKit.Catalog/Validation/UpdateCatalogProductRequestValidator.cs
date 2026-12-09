using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a product full replace. Delegates verbatim to
/// CatalogService.ValidateProduct — the same helper, checks, order and
/// messages as <see cref="CreateCatalogProductRequestValidator"/> (the
/// service ran the one helper from both CreateProductCoreAsync and
/// UpdateProductCoreAsync).
/// </summary>
public sealed class UpdateCatalogProductRequestValidator : AbstractValidator<UpdateCatalogProductRequest>
{
    public UpdateCatalogProductRequestValidator()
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
