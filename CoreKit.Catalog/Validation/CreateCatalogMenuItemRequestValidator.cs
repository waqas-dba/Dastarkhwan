using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a menu-item placement creation. Delegates
/// verbatim to CatalogService.ValidateItem (Items partial): the price under
/// the D-100 money standard (ValidateMoney); description / Urdu description
/// at most 1000. ProductId and SectionId carry no shape rule in the service
/// — they resolve against the caller's own store/menu there and answer
/// catalog.not_found, so none is invented here.
/// </summary>
public sealed class CreateCatalogMenuItemRequestValidator : AbstractValidator<CreateCatalogMenuItemRequest>
{
    public CreateCatalogMenuItemRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateItem(request.Price, request.Description, request.DescriptionUrdu) is null)
            .WithMessage((request, _) => CatalogService.ValidateItem(request.Price, request.Description, request.DescriptionUrdu) ?? string.Empty);
    }
}
