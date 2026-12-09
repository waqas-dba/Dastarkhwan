using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a menu full replace. Delegates verbatim to
/// CatalogService.ValidateMenu — the same helper, checks, order and messages
/// as <see cref="CreateCatalogMenuRequestValidator"/>. The archived-menu
/// freeze stays in the service (it reads persisted state and answers with
/// its own catalog.menu_archived code, before this validation runs).
/// </summary>
public sealed class UpdateCatalogMenuRequestValidator : AbstractValidator<UpdateCatalogMenuRequest>
{
    public UpdateCatalogMenuRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateMenu(request.Name, request.NameUrdu, request.Description) is null)
            .WithMessage((request, _) => CatalogService.ValidateMenu(request.Name, request.NameUrdu, request.Description) ?? string.Empty);
    }
}
