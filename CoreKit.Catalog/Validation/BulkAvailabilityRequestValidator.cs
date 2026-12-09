using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a bulk availability edit (A-08, D-132). Rules
/// lifted verbatim from CatalogService.BulkSetAvailabilityAsync and its
/// ValidateBulkIds helper, in the order the service checks them: the target
/// must be a defined enum member; a branch id is required iff the target is
/// BranchOverride and forbidden otherwise; the id list must be present and
/// non-empty; and the DE-DUPLICATED id count must not exceed
/// CatalogService.MaxBulkBatchSize (200). What stays in the service: menu
/// resolution and the archived freeze, per-id resolution inside the menu
/// (catalog.not_found with the offending ids), branch resolution, and the
/// whole all-or-nothing application.
/// </summary>
public sealed class BulkAvailabilityRequestValidator : AbstractValidator<BulkAvailabilityRequest>
{
    public BulkAvailabilityRequestValidator()
    {
        RuleFor(request => request.Target)
            .Must(target => Enum.IsDefined(target))
            .WithMessage("The bulk availability target is not recognized.");

        RuleFor(request => request)
            .Must(request => request.Target != BulkAvailabilityTarget.BranchOverride || request.BranchId is not null)
            .WithMessage("A branch is required for a branch-override bulk edit.")
            .When(request => Enum.IsDefined(request.Target));

        RuleFor(request => request)
            .Must(request => request.Target == BulkAvailabilityTarget.BranchOverride || request.BranchId is null)
            .WithMessage("A branch may only be named for a branch-override bulk edit.")
            .When(request => Enum.IsDefined(request.Target));

        RuleFor(request => request.MenuItemIds)
            .Must(ids => ids is not null && ids.Count > 0)
            .WithMessage("At least one menu item must be selected.");

        RuleFor(request => request.MenuItemIds)
            .Must(ids => ids is null || ids.Distinct().Count() <= CatalogService.MaxBulkBatchSize)
            .WithMessage($"A bulk edit is limited to {CatalogService.MaxBulkBatchSize} menu items per request.");
    }
}
