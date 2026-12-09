using CoreKit.Catalog.Contracts;
using CoreKit.Catalog.Services;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Validates the shape of a branch item override. The single rule is lifted
/// verbatim from CatalogService.SetBranchOverrideAsync: the override price
/// (null = no price override, always valid) must pass the D-100 money
/// standard under the "override price" label — delegated to
/// CatalogService.ValidateMoney so the range/scale checks and messages can
/// never diverge. Branch resolution stays in the service (a foreign branch
/// answers catalog.not_found, never a distinguishable validation message).
/// </summary>
public sealed class SetCatalogBranchOverrideRequestValidator : AbstractValidator<SetCatalogBranchOverrideRequest>
{
    public SetCatalogBranchOverrideRequestValidator()
    {
        RuleFor(request => request.Price)
            .Must(price => CatalogService.ValidateMoney(price, "override price") is null)
            .WithMessage((_, price) => CatalogService.ValidateMoney(price, "override price") ?? string.Empty);
    }
}
