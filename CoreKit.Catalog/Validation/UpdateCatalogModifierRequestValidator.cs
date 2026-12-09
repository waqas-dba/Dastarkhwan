using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a modifier full replace. Delegates verbatim to
/// CatalogService.ValidateNamedPrice — the same helper, checks, order and
/// messages as <see cref="CreateCatalogModifierRequestValidator"/>.
/// </summary>
public sealed class UpdateCatalogModifierRequestValidator : AbstractValidator<UpdateCatalogModifierRequest>
{
    public UpdateCatalogModifierRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateNamedPrice(request.Name, request.NameUrdu, request.PriceDelta) is null)
            .WithMessage((request, _) => CatalogService.ValidateNamedPrice(request.Name, request.NameUrdu, request.PriceDelta) ?? string.Empty);
    }
}
