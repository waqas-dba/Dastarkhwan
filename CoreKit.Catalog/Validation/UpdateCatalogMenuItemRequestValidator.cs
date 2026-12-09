using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a menu-item placement full replace. Delegates
/// verbatim to CatalogService.ValidateItem — the same helper, checks, order
/// and messages as <see cref="CreateCatalogMenuItemRequestValidator"/>.
/// </summary>
public sealed class UpdateCatalogMenuItemRequestValidator : AbstractValidator<UpdateCatalogMenuItemRequest>
{
    public UpdateCatalogMenuItemRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateItem(request.Price, request.Description, request.DescriptionUrdu) is null)
            .WithMessage((request, _) => CatalogService.ValidateItem(request.Price, request.Description, request.DescriptionUrdu) ?? string.Empty);
    }
}
