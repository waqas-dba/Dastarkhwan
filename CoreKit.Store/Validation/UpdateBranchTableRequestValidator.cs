using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a table replace. Every rule is lifted verbatim
/// from StoreService.ValidateTable (Tables partial), which this validator
/// delegates to so the messages and their order can never diverge: the
/// cleaned name required, at most 160 characters; the capacity, when given,
/// between 1 and 100 seats; the cleaned notes at most 500 characters. What
/// stays in the service: the section must belong to the same branch
/// (store.not_found, STR-SEC-003) and the active-table name uniqueness
/// (store.table_name_taken, a database check).
/// </summary>
public sealed class UpdateBranchTableRequestValidator : AbstractValidator<UpdateBranchTableRequest>
{
    public UpdateBranchTableRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => StoreService.ValidateTable(request.Name, request.Capacity, request.Notes) is null)
            .WithMessage((request, _) => StoreService.ValidateTable(request.Name, request.Capacity, request.Notes) ?? string.Empty);
    }
}
