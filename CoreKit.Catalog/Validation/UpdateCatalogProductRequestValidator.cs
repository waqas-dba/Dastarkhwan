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
