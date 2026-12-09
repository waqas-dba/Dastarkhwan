using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates the shape of a weekly-hours replace. The rules are lifted
/// verbatim from StoreService.UpdateBranchHoursAsync and its
/// ValidateWeeklyHours helper, in the order the service checks them: the
/// days list is required (the service's own null guard answers the same
/// message before store resolution; this rule keeps the validator correct
/// standalone); then the whole week must pass ValidateWeeklyHours —
/// delegated to the lifted helper so its ordering (no empty day entries, no
/// unrecognized weekday, at most 7 entries / one per weekday, each day's
/// interval set valid including the MaxIntervalsPerDay cap, and the
/// cross-day overnight-spill checks) and its messages can never diverge.
/// Each day is additionally carried through BranchDayHoursDtoValidator via
/// RuleForEach, after the delegation, so the delegated message remains the
/// first error exactly as the service answered it. What stays in the
/// service: spill consistency against the branch's STORED special dates and
/// the special-date write window — both read persisted state.
/// </summary>
public sealed class UpdateBranchHoursRequestValidator : AbstractValidator<UpdateBranchHoursRequest>
{
    public UpdateBranchHoursRequestValidator()
    {
        RuleFor(request => request.Days)
            .Must(days => days is not null)
            .WithMessage("The weekly hours are required.");

        When(request => request.Days is not null, () =>
        {
            RuleFor(request => request.Days)
                .Must(days => StoreService.ValidateWeeklyHours(days) is null)
                .WithMessage((_, days) => StoreService.ValidateWeeklyHours(days) ?? string.Empty);

            RuleForEach(request => request.Days)
                .SetValidator(new BranchDayHoursDtoValidator());
        });
    }
}
