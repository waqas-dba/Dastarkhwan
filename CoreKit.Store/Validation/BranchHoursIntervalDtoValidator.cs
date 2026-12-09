using CoreKit.Store.Contracts;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates one branch-hours interval. The single rule is lifted from
/// StoreService.ValidateIntervalSet (Hours partial, D-050): an interval may
/// not open and close at the same time — OpensAt equal to ClosesAt cannot be
/// distinguished from a zero-length data-entry error, and there is
/// deliberately no "24-hour" encoding. (ClosesAt earlier than OpensAt is a
/// valid OVERNIGHT interval.) Used as a child validator by
/// BranchDayHoursDtoValidator; the day-level message wording ("on {day}")
/// comes from the parent's delegation to ValidateIntervalSet, which runs
/// first, so this validator's message is never the service's first error.
/// </summary>
public sealed class BranchHoursIntervalDtoValidator : AbstractValidator<BranchHoursIntervalDto>
{
    public BranchHoursIntervalDtoValidator()
    {
        RuleFor(interval => interval)
            .Must(interval => interval.OpensAt != interval.ClosesAt)
            .WithMessage((interval, _) =>
                $"An interval may not open and close at the same time ({interval.OpensAt}); there is no 24-hour encoding — split the day into intervals instead.");
    }
}
