using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a special-date hours replace. Every rule is lifted
/// verbatim from StoreService.ValidateSpecialHours (Hours partial), which
/// this validator delegates to so messages and order can never diverge: no
/// empty intervals; the reason, when present, at most 160 characters; a
/// closed date carries no intervals; otherwise the interval set must be
/// valid (BranchDayHoursDtoValidator's set rules — the
/// MaxIntervalsPerDay cap, no duplicate starts, no zero-length interval, no
/// overlaps after overnight normalization). What stays in the service: the
/// special-date write window (branch-local yesterday to +366 days) and
/// spill consistency against the neighbouring dates' effective sets — both
/// depend on the branch and on persisted state.
/// </summary>
public sealed class UpdateBranchSpecialHoursRequestValidator : AbstractValidator<UpdateBranchSpecialHoursRequest>
{
    public UpdateBranchSpecialHoursRequestValidator()
    {
        RuleFor(request => request)
            .Must(request => StoreService.ValidateSpecialHours(request) is null)
            .WithMessage((request, _) => StoreService.ValidateSpecialHours(request) ?? string.Empty);
    }
}
