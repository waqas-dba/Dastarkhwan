using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a bulk price adjustment (A-08, D-132). Rules
/// lifted verbatim from CatalogService.BulkAdjustPricesAsync and its
/// ValidateBulkIds helper, in the order the service checks them: target and
/// mode must be defined enum members; a branch id is required iff the
/// target is BranchOverridePrice and forbidden otherwise; a percent-delta
/// value must lie in (−100, +1000] (the range BulkPriceRequest's contract
/// documents and the service enforced); the id list must be present and
/// non-empty; and the DE-DUPLICATED id count must not exceed
/// CatalogService.MaxBulkBatchSize (200). What stays in the service: the
/// per-item price computation (TryComputeBulkPrice — a delta against a null
/// price leg, and the computed result under the D-100 money standard, are
/// per-row facts that fail the batch naming the item), menu/branch/id
/// resolution, and the whole all-or-nothing application.
/// </summary>
public sealed class BulkPriceRequestValidator : AbstractValidator<BulkPriceRequest>
{
    public BulkPriceRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => Enum.IsDefined(request.Target) && Enum.IsDefined(request.Mode))
            .WithMessage("The bulk price target or mode is not recognized.");

        RuleFor(request => request)
            .Must(request => request.Target != BulkPriceTarget.BranchOverridePrice || request.BranchId is not null)
            .WithMessage("A branch is required for a branch-override price edit.")
            .When(request => Enum.IsDefined(request.Target) && Enum.IsDefined(request.Mode));

        RuleFor(request => request)
            .Must(request => request.Target == BulkPriceTarget.BranchOverridePrice || request.BranchId is null)
            .WithMessage("A branch may only be named for a branch-override price edit.")
            .When(request => Enum.IsDefined(request.Target) && Enum.IsDefined(request.Mode));

        RuleFor(request => request.Value)
            .Must(value => value > -100m && value <= 1000m)
            .WithMessage("The percent adjustment must be greater than -100 and at most 1000.")
            .When(request => request.Mode == BulkPriceMode.PercentDelta);

        RuleFor(request => request.MenuItemIds)
            .Must(ids => ids is not null && ids.Count > 0)
            .WithMessage("At least one menu item must be selected.");

        RuleFor(request => request.MenuItemIds)
            .Must(ids => ids is null || ids.Distinct().Count() <= CatalogService.MaxBulkBatchSize)
            .WithMessage($"A bulk edit is limited to {CatalogService.MaxBulkBatchSize} menu items per request.");
    }
}
