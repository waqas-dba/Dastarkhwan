using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a modifier-group full replace. Delegates verbatim
/// to CatalogService.ValidateGroup — the same helper, checks, order and
/// messages as <see cref="CreateCatalogModifierGroupRequestValidator"/>.
/// </summary>
public sealed class UpdateCatalogModifierGroupRequestValidator : AbstractValidator<UpdateCatalogModifierGroupRequest>
{
    public UpdateCatalogModifierGroupRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateGroup(request.Name, request.NameUrdu,
                request.IsRequired, request.MinSelections, request.MaxSelections) is null)
            .WithMessage((request, _) => CatalogService.ValidateGroup(request.Name, request.NameUrdu,
                request.IsRequired, request.MinSelections, request.MaxSelections) ?? string.Empty);
    }
}
