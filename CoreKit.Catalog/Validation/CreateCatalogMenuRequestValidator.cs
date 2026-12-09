using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a menu creation. Delegates verbatim to
/// CatalogService.ValidateMenu: cleaned name required, at most 160; Urdu
/// name at most 160; description at most 1000. DisplayOrder carries no
/// service-side range rule and none is invented here.
/// </summary>
public sealed class CreateCatalogMenuRequestValidator : AbstractValidator<CreateCatalogMenuRequest>
{
    public CreateCatalogMenuRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateMenu(request.Name, request.NameUrdu, request.Description) is null)
            .WithMessage((request, _) => CatalogService.ValidateMenu(request.Name, request.NameUrdu, request.Description) ?? string.Empty);
    }
}
