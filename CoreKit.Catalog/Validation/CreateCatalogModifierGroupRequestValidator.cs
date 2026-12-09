using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a modifier-group creation. Delegates verbatim to
/// CatalogService.ValidateGroup (Variants partial): cleaned name required,
/// at most 120; Urdu name at most 160; the selection rules (spec §7.6) —
/// minimum not negative, maximum at least one, minimum not above maximum,
/// and a required group needs a minimum of at least one — under the
/// service's single compound message. The database check constraint
/// CK_CAT_ModifierGroups_SelectionRules remains the backstop, and the
/// name-taken check stays in the service (catalog.duplicate_modifier_group_name).
/// </summary>
public sealed class CreateCatalogModifierGroupRequestValidator : AbstractValidator<CreateCatalogModifierGroupRequest>
{
    public CreateCatalogModifierGroupRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => CatalogService.ValidateGroup(request.Name, request.NameUrdu,
                request.IsRequired, request.MinSelections, request.MaxSelections) is null)
            .WithMessage((request, _) => CatalogService.ValidateGroup(request.Name, request.NameUrdu,
                request.IsRequired, request.MinSelections, request.MaxSelections) ?? string.Empty);
    }
}
