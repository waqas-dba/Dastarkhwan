using CoreKit.Catalog.Contracts;
using FluentValidation;

namespace CoreKit.Catalog.Validation;

/// <summary>
/// Shape validation for the atomic menu reorder (P4/QA-04): both lists must
/// be present, carry no empty/duplicate ids, and name each section's item
/// list at most once. Whether the ids form an exact permutation of THIS
/// menu's sections/items is a database fact and stays in the service
/// (catalog.validation there too — a foreign id is indistinguishable from a
/// missing one, so no existence oracle either way).
/// </summary>
public sealed class ReorderCatalogMenuRequestValidator : AbstractValidator<ReorderCatalogMenuRequest>
{
    public ReorderCatalogMenuRequestValidator()
    {
        RuleFor(request => request.SectionIds)
            .Must(ids => ids is not null)
            .WithMessage("The ordered section list is required.")
            .Must(ids => ids is null || ids.All(id => id != Guid.Empty))
            .WithMessage("A section id in the reorder is missing.")
            .Must(ids => ids is null || ids.Distinct().Count() == ids.Count)
            .WithMessage("A section appears twice in the reorder.");
        RuleFor(request => request.ItemsBySection)
            .Must(entries => entries is not null)
            .WithMessage("The ordered item lists are required.")
            .Must(entries => entries is null || entries.All(e => e is not null && e.ItemIds is not null))
            .WithMessage("An item list in the reorder is missing.")
            .Must(entries => entries is null
                || entries.Select(e => e?.SectionId).Distinct().Count() == entries.Count)
            .WithMessage("A section's items are listed twice in the reorder.")
            .Must(entries => entries is null
                || entries.SelectMany(e => e?.ItemIds ?? Array.Empty<Guid>())
                    .All(id => id != Guid.Empty))
            .WithMessage("An item id in the reorder is missing.")
            .Must(entries => entries is null
                || entries.SelectMany(e => e?.ItemIds ?? Array.Empty<Guid>())
                        .Distinct().Count()
                    == entries.Sum(e => e?.ItemIds?.Count ?? 0))
            .WithMessage("An item appears twice in the reorder.");
    }
}
