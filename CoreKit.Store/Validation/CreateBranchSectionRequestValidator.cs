using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a section-creation request. Every rule is lifted
/// verbatim from StoreService.ValidateSection (Tables partial), which this
/// validator delegates to so the messages and their order can never diverge:
/// the cleaned name required, at most 160 characters; the display order
/// cannot be negative. Section-name uniqueness within the branch is a
/// database check and stays in the service (store.section_name_taken).
/// </summary>
public sealed class CreateBranchSectionRequestValidator : AbstractValidator<CreateBranchSectionRequest>
{
    public CreateBranchSectionRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => StoreService.ValidateSection(request.Name, request.DisplayOrder) is null)
            .WithMessage((request, _) => StoreService.ValidateSection(request.Name, request.DisplayOrder) ?? string.Empty);
    }
}
