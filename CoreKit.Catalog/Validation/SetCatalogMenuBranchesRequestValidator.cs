using CoreKit.Catalog.Contracts;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a menu branch-assignment replace. The single rule
/// is lifted verbatim from CatalogService.SetMenuBranchesAsync: the branch
/// id list must be present (the service's guard answered
/// "The branch assignment is required." when the request or its list was
/// null). An EMPTY list is valid by design — it means the menu applies to
/// ALL branches (CAT-10, decision 4) — so no non-empty rule is added.
/// Whether each named branch belongs to the caller's store stays in the
/// service (catalog.not_found, ids indistinguishable).
/// </summary>
public sealed class SetCatalogMenuBranchesRequestValidator : AbstractValidator<SetCatalogMenuBranchesRequest>
{
    public SetCatalogMenuBranchesRequestValidator()
    {
        RuleFor(request => request.BranchIds)
            .Must(branchIds => branchIds is not null)
            .WithMessage("The branch assignment is required.");
    }
}
