using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a table-creation request. Every rule is lifted
/// verbatim from StoreService.ValidateTable (Tables partial), which this
/// validator delegates to so the messages and their order can never diverge:
/// the cleaned name required, at most 160 characters; the capacity, when
/// given, between 1 and 100 seats; the cleaned notes at most 500 characters.
/// What stays in the service: the section must belong to the same branch (a
/// foreign section answers store.not_found, never a validation error —
/// STR-SEC-003) and the active-table name uniqueness
/// (store.table_name_taken, a database check).
/// </summary>
public sealed class CreateBranchTableRequestValidator : AbstractValidator<CreateBranchTableRequest>
{
    public CreateBranchTableRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => StoreService.ValidateTable(request.Name, request.Capacity, request.Notes) is null)
            .WithMessage((request, _) => StoreService.ValidateTable(request.Name, request.Capacity, request.Notes) ?? string.Empty);
    }
}
