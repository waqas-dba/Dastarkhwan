using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a variant full replace. Delegates verbatim to
/// CatalogService.ValidateNamedPrice — the same helper, checks, order and
/// messages as <see cref="CreateCatalogVariantRequestValidator"/>.
/// </summary>
public sealed class UpdateCatalogVariantRequestValidator : AbstractValidator<UpdateCatalogVariantRequest>
{
    public UpdateCatalogVariantRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateNamedPrice(request.Name, request.NameUrdu, request.Price) is null)
            .WithMessage((request, _) => CatalogService.ValidateNamedPrice(request.Name, request.NameUrdu, request.Price) ?? string.Empty);
    }
}
