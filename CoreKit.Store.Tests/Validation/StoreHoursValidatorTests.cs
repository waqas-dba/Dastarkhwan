using Xunit;
using CoreKit.Store.Contracts;
using CoreKit.Store.Validation;

namespace CoreKit.Store.Tests.Validation;

// Validator unit tests for the branch-hours request shapes (FluentValidation
// Stage 4). The caps asserted here are the service's own (StoreService.Hours:
// at most 7 day entries / one per weekday, at most MaxIntervalsPerDay = 4
// intervals per day, no zero-length interval, no overlaps after overnight
// normalization) — never invented.
public sealed class StoreHoursValidatorTests
{
    private readonly UpdateBranchHoursRequestValidator _weekly = new();
    private readonly UpdateBranchSpecialHoursRequestValidator _special = new();
    private readonly BranchDayHoursDtoValidator _day = new();
    private readonly BranchHoursIntervalDtoValidator _interval = new();

    private static BranchHoursIntervalDto Interval(int openH, int openM, int closeH, int closeM)
        => new(new TimeOnly(openH, openM), new TimeOnly(closeH, closeM));

    private static BranchDayHoursDto Day(DayOfWeek day, params BranchHoursIntervalDto[] intervals)
        => new(day, intervals);

    // --- Interval child validator -------------------------------------------------

    [Fact]
    public void Interval_SameDayAndOvernight_Pass_ZeroLength_Fails()
    {
        Assert.True(_interval.Validate(Interval(9, 0, 17, 0)).IsValid);
        Assert.True(_interval.Validate(Interval(18, 0, 2, 0)).IsValid); // overnight
        Assert.False(_interval.Validate(Interval(9, 0, 9, 0)).IsValid);
    }

    // --- Day child validator ---------------------------------------------------------

    [Fact]
    public void Day_IntervalCapBoundary_4Passes_5Fails()
    {
        var four = Day(DayOfWeek.Monday,
            Interval(6, 0, 8, 0), Interval(9, 0, 11, 0), Interval(12, 0, 14, 0), Interval(18, 0, 22, 0));
        Assert.True(_day.Validate(four).IsValid);

        var five = Day(DayOfWeek.Monday,
            Interval(5, 0, 6, 0), Interval(7, 0, 8, 0), Interval(9, 0, 11, 0),
            Interval(12, 0, 14, 0), Interval(18, 0, 22, 0));
        var result = _day.Validate(five);
        Assert.False(result.IsValid);
        Assert.Equal("At most 4 intervals may be set on Monday.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Day_DuplicateStart_Overlap_AndZeroLength_Fail()
    {
        Assert.False(_day.Validate(Day(DayOfWeek.Tuesday, Interval(9, 0, 11, 0), Interval(9, 0, 12, 0))).IsValid);
        var overlap = _day.Validate(Day(DayOfWeek.Tuesday, Interval(9, 0, 12, 0), Interval(11, 0, 13, 0)));
        Assert.False(overlap.IsValid);
        Assert.Equal("Intervals on Tuesday may not overlap.", overlap.Errors[0].ErrorMessage);
        Assert.False(_day.Validate(Day(DayOfWeek.Tuesday, Interval(9, 0, 9, 0))).IsValid);
    }

    [Fact]
    public void Day_EmptyIntervals_IsAClosedDay_AndPasses()
        => Assert.True(_day.Validate(Day(DayOfWeek.Sunday)).IsValid);

    // --- Weekly request validator -------------------------------------------------------

    [Fact]
    public void Weekly_NullDays_FailsWithServiceMessage()
    {
        var result = _weekly.Validate(new UpdateBranchHoursRequest(null!));
        Assert.False(result.IsValid);
        Assert.Equal("The weekly hours are required.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Weekly_FullWeek_Passes()
    {
        var days = Enum.GetValues<DayOfWeek>()
            .Select(d => Day(d, Interval(9, 0, 22, 0))).ToArray();
        Assert.True(_weekly.Validate(new UpdateBranchHoursRequest(days)).IsValid);
    }

    [Fact]
    public void Weekly_MoreThanSevenEntries_Fails()
    {
        var days = Enum.GetValues<DayOfWeek>()
            .Select(d => Day(d, Interval(9, 0, 22, 0)))
            .Append(Day(DayOfWeek.Monday, Interval(9, 0, 22, 0))).ToArray();
        var result = _weekly.Validate(new UpdateBranchHoursRequest(days));
        Assert.False(result.IsValid);
        Assert.Equal("The weekly hours may carry at most one entry per weekday.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Weekly_DuplicateWeekday_Fails()
    {
        var result = _weekly.Validate(new UpdateBranchHoursRequest(new[]
        {
            Day(DayOfWeek.Monday, Interval(9, 0, 12, 0)),
            Day(DayOfWeek.Monday, Interval(13, 0, 22, 0))
        }));
        Assert.False(result.IsValid);
        Assert.Equal("The weekly hours may carry at most one entry per weekday.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Weekly_UnrecognizedWeekday_Fails()
    {
        var result = _weekly.Validate(new UpdateBranchHoursRequest(new[]
        {
            Day((DayOfWeek)99, Interval(9, 0, 12, 0))
        }));
        Assert.False(result.IsValid);
        Assert.Equal("The weekly hours contain an unrecognized weekday.", result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Weekly_OvernightSpillIntoNextDay_Fails_ButClearSpill_Passes()
    {
        var conflict = _weekly.Validate(new UpdateBranchHoursRequest(new[]
        {
            Day(DayOfWeek.Monday, Interval(18, 0, 2, 0)),
            Day(DayOfWeek.Tuesday, Interval(1, 0, 3, 0))
        }));
        Assert.False(conflict.IsValid);
        Assert.Contains("overlaps an interval opening", conflict.Errors[0].ErrorMessage);

        var clear = _weekly.Validate(new UpdateBranchHoursRequest(new[]
        {
            Day(DayOfWeek.Monday, Interval(18, 0, 2, 0)),
            Day(DayOfWeek.Tuesday, Interval(3, 0, 5, 0))
        }));
        Assert.True(clear.IsValid);
    }

    [Fact]
    public void Weekly_DayCapIsEnforcedThroughChildValidators()
    {
        var result = _weekly.Validate(new UpdateBranchHoursRequest(new[]
        {
            Day(DayOfWeek.Wednesday,
                Interval(5, 0, 6, 0), Interval(7, 0, 8, 0), Interval(9, 0, 11, 0),
                Interval(12, 0, 14, 0), Interval(18, 0, 22, 0))
        }));
        Assert.False(result.IsValid);
        Assert.Equal("At most 4 intervals may be set on Wednesday.", result.Errors[0].ErrorMessage);
    }

    // --- Special-date request validator -----------------------------------------------------

    private static readonly DateOnly SomeDate = new(2027, 1, 15);

    [Fact]
    public void Special_ClosedMarkerWithoutIntervals_Passes()
        => Assert.True(_special.Validate(
            new UpdateBranchSpecialHoursRequest(SomeDate, true, Array.Empty<BranchHoursIntervalDto>(), "Eid")).IsValid);

    [Fact]
    public void Special_ClosedMarkerWithIntervals_Fails()
    {
        var result = _special.Validate(new UpdateBranchSpecialHoursRequest(
            SomeDate, true, new[] { Interval(9, 0, 12, 0) }));
        Assert.False(result.IsValid);
        Assert.Equal("A closed special date carries no intervals; submit either the closed marker or an interval set, not both.",
            result.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Special_IntervalSet_Passes_AndReasonBoundary()
    {
        Assert.True(_special.Validate(new UpdateBranchSpecialHoursRequest(
            SomeDate, false, new[] { Interval(5, 0, 6, 0), Interval(19, 0, 23, 0) }, "Ramadan")).IsValid);
        Assert.True(_special.Validate(new UpdateBranchSpecialHoursRequest(
            SomeDate, true, Array.Empty<BranchHoursIntervalDto>(), new string('r', 160))).IsValid);
        var over = _special.Validate(new UpdateBranchSpecialHoursRequest(
            SomeDate, true, Array.Empty<BranchHoursIntervalDto>(), new string('r', 161)));
        Assert.False(over.IsValid);
        Assert.Equal("The special-hours reason must be at most 160 characters.", over.Errors[0].ErrorMessage);
    }

    [Fact]
    public void Special_OverlappingIntervals_Fail()
        => Assert.False(_special.Validate(new UpdateBranchSpecialHoursRequest(
            SomeDate, false, new[] { Interval(9, 0, 12, 0), Interval(11, 0, 13, 0) })).IsValid);

    [Fact]
    public void Special_ClearOverride_Passes()
        => Assert.True(_special.Validate(new UpdateBranchSpecialHoursRequest(
            SomeDate, false, Array.Empty<BranchHoursIntervalDto>())).IsValid);
}
