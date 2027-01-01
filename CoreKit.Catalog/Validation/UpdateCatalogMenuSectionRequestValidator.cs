using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a menu-section full replace. Delegates verbatim
/// to CatalogService.ValidateSection — the same helper, checks, order and
/// messages as <see cref="CreateCatalogMenuSectionRequestValidator"/>.
/// </summary>
public sealed class UpdateCatalogMenuSectionRequestValidator : AbstractValidator<UpdateCatalogMenuSectionRequest>
{
    public UpdateCatalogMenuSectionRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateSection(request.Name, request.ShowFrom, request.ShowTo) is null)
            .WithMessage((request, _) => CatalogService.ValidateSection(request.Name, request.ShowFrom, request.ShowTo) ?? string.Empty);
    }
}
