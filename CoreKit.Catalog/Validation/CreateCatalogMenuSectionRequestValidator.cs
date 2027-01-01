using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a menu-section creation. Delegates verbatim to
/// CatalogService.ValidateSection (Items partial): cleaned name required,
/// at most 120. The name-taken check stays in the
/// service — it is a database check answering with its own
/// catalog.section_name_taken code.
/// </summary>
public sealed class CreateCatalogMenuSectionRequestValidator : AbstractValidator<CreateCatalogMenuSectionRequest>
{
    public CreateCatalogMenuSectionRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateSection(request.Name, request.ShowFrom, request.ShowTo) is null)
            .WithMessage((request, _) => CatalogService.ValidateSection(request.Name, request.ShowFrom, request.ShowTo) ?? string.Empty);
    }
}
