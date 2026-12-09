using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using FluentValidation;

namespace CoreKit.Store.Validation;

/// <summary>
/// Validates one weekday's hours. The interval-set rule is lifted verbatim
/// from StoreService.ValidateIntervalSet (Hours partial), which this
/// validator delegates to so messages can never diverge: no empty entries;
/// at most StoreService.MaxIntervalsPerDay (4, D-050) intervals per day; no
/// two intervals starting at the same time; no zero-length interval;
/// intervals non-overlapping after overnight normalization. Each interval is
/// additionally carried through BranchHoursIntervalDtoValidator via
/// RuleForEach. Used as a child validator by UpdateBranchHoursRequestValidator.
/// </summary>
public sealed class BranchDayHoursDtoValidator : AbstractValidator<BranchDayHoursDto>
{
    public BranchDayHoursDtoValidator()
    {
        RuleFor(day => day.Intervals)
            .Must((day, intervals) => StoreService.ValidateIntervalSet(intervals, $"on {day.Day}") is null)
            .WithMessage((day, intervals) => StoreService.ValidateIntervalSet(intervals, $"on {day.Day}") ?? string.Empty);

        RuleForEach(day => day.Intervals)
            .SetValidator(new BranchHoursIntervalDtoValidator());
    }
}
