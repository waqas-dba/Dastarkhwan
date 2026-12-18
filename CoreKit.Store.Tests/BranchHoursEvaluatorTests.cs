using CoreKit.Store.Contracts;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// ST-06 evaluator coverage (spec §C.8 H-group): the pure BranchHoursEvaluator
/// over hand-built DTOs — overnight intervals and their spill, split shifts,
/// special-date overrides in both directions (closed-over-open and
/// open-over-closed), a special-closed yesterday producing no spill, timezone
/// evaluation in branch-local time, open-inclusive / close-exclusive boundaries,
/// the MVP-20 thirty-one-day next-opening scan, and the fail-closed edges (unresolvable
/// timezone, zero-length interval). All instants are Asia/Karachi (UTC+5, no
/// DST): December 2026 — the 7th is a Monday, the 11th a Friday.
/// </summary>
public sealed class BranchHoursEvaluatorTests
{
    private static readonly Guid BranchId = Guid.NewGuid();
    private const string Karachi = "Asia/Karachi";

    private static BranchHoursIntervalDto Iv(int openH, int openM, int closeH, int closeM)
        => new(new TimeOnly(openH, openM), new TimeOnly(closeH, closeM));

    private static BranchDayHoursDto Day(DayOfWeek day, params BranchHoursIntervalDto[] intervals)
        => new(day, intervals);

    private static BranchHoursDto Hours(BranchDayHoursDto[] weekly, params BranchSpecialDateHoursDto[] specials)
        => new(Karachi, weekly, specials);

    private static DateTime Utc(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, DateTimeKind.Utc);

    private static BranchDayHoursDto[] WeekdaysNineToFive => new[]
    {
        Day(DayOfWeek.Monday, Iv(9, 0, 17, 0)), Day(DayOfWeek.Tuesday, Iv(9, 0, 17, 0)),
        Day(DayOfWeek.Wednesday, Iv(9, 0, 17, 0)), Day(DayOfWeek.Thursday, Iv(9, 0, 17, 0)),
        Day(DayOfWeek.Friday, Iv(9, 0, 17, 0))
    };

    [Fact]
    public void Same_day_interval_is_open_inclusive_and_close_exclusive()
    {
        var hours = Hours(WeekdaysNineToFive);
        // Monday 09:00 PKT sharp = 04:00 UTC: open, closing at 17:00 PKT = 12:00 UTC.
        var atOpen = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(7, 4));
        Assert.True(atOpen.IsOpen);
        Assert.Equal(Utc(7, 12), atOpen.NextClosingUtc);
        Assert.Null(atOpen.NextOpeningUtc); // while open, a next opening would be ambiguous
        // Monday 17:00 PKT sharp = 12:00 UTC: closed; next opening Tuesday 09:00 PKT.
        var atClose = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(7, 12));
        Assert.False(atClose.IsOpen);
        Assert.Equal(Utc(8, 4), atClose.NextOpeningUtc);
        Assert.Null(atClose.NextClosingUtc);
        // One minute before opening: closed, opening at 04:00 UTC.
        var before = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(7, 3, 59));
        Assert.False(before.IsOpen);
        Assert.Equal(Utc(7, 4), before.NextOpeningUtc);
    }

    [Fact]
    public void Overnight_interval_spills_past_midnight_and_closes_on_time()
    {
        // The pinned H-group case: Friday 18:00–02:00.
        var hours = Hours(new[] { Day(DayOfWeek.Friday, Iv(18, 0, 2, 0)) });
        // Friday 23:30 PKT (18:30 UTC): open, closing Saturday 02:00 PKT = Friday 21:00 UTC.
        var evening = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(11, 18, 30));
        Assert.True(evening.IsOpen);
        Assert.Equal(Utc(11, 21), evening.NextClosingUtc);
        // Saturday 01:30 PKT (Friday 20:30 UTC): still open on yesterday's spill.
        var spill = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(11, 20, 30));
        Assert.True(spill.IsOpen);
        Assert.Equal(Utc(11, 21), spill.NextClosingUtc);
        // Saturday 02:00 PKT sharp (21:00 UTC): closed (close-exclusive).
        Assert.False(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(11, 21)).IsOpen);
        // Friday 17:00 PKT (12:00 UTC): closed, opening at 18:00 PKT = 13:00 UTC.
        var before = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(11, 12));
        Assert.False(before.IsOpen);
        Assert.Equal(Utc(11, 13), before.NextOpeningUtc);
    }

    [Fact]
    public void Split_shift_gap_is_closed_with_the_second_interval_as_next_opening()
    {
        var hours = Hours(new[] { Day(DayOfWeek.Saturday, Iv(10, 0, 14, 0), Iv(18, 0, 23, 0)) });
        // Saturday 11:00 PKT (06:00 UTC): open in the first shift, closing 14:00 PKT = 09:00 UTC.
        var morning = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(12, 6));
        Assert.True(morning.IsOpen);
        Assert.Equal(Utc(12, 9), morning.NextClosingUtc);
        // Saturday 15:00 PKT (10:00 UTC): the gap — closed, reopening 18:00 PKT = 13:00 UTC.
        var gap = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(12, 10));
        Assert.False(gap.IsOpen);
        Assert.Equal(Utc(12, 13), gap.NextOpeningUtc);
        // Today's display intervals are the effective set, in opening order.
        Assert.Equal(new[] { Iv(10, 0, 14, 0), Iv(18, 0, 23, 0) }, gap.TodayIntervals);
    }

    [Fact]
    public void Closed_weekday_reports_the_next_scheduled_opening()
    {
        var hours = Hours(WeekdaysNineToFive);
        // Sunday 12:00 PKT (07:00 UTC): no Sunday rows — closed; Monday 09:00 PKT next.
        var sunday = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(13, 7));
        Assert.False(sunday.IsOpen);
        Assert.Equal(Utc(14, 4), sunday.NextOpeningUtc);
        Assert.Empty(sunday.TodayIntervals);
    }

    [Fact]
    public void Special_closed_date_overrides_an_open_weekly_day()
    {
        var eid = new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 7), true, Array.Empty<BranchHoursIntervalDto>(), "Eid");
        var hours = Hours(WeekdaysNineToFive, eid);
        // Monday 10:00 PKT (05:00 UTC) would be open weekly — the marker closes it,
        // and the next opening moves to Tuesday 09:00 PKT.
        var verdict = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(7, 5));
        Assert.False(verdict.IsOpen);
        Assert.Equal(Utc(8, 4), verdict.NextOpeningUtc);
        Assert.Empty(verdict.TodayIntervals);
    }

    [Fact]
    public void Special_intervals_replace_the_weekly_day_entirely()
    {
        var lateNight = new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 7), false, new[] { Iv(20, 0, 23, 0) });
        var hours = Hours(WeekdaysNineToFive, lateNight);
        // Monday 12:00 PKT (07:00 UTC): the weekly 09–17 no longer applies — closed.
        var noon = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(7, 7));
        Assert.False(noon.IsOpen);
        Assert.Equal(Utc(7, 15), noon.NextOpeningUtc); // 20:00 PKT
        // Monday 21:00 PKT (16:00 UTC): open on the special set.
        Assert.True(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(7, 16)).IsOpen);
    }

    [Fact]
    public void Special_intervals_open_an_otherwise_closed_day()
    {
        var sundayEvent = new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 13), false, new[] { Iv(10, 0, 14, 0) });
        var hours = Hours(WeekdaysNineToFive, sundayEvent);
        // Sunday 11:00 PKT (06:00 UTC): open only because of the special date.
        Assert.True(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(13, 6)).IsOpen);
    }

    [Fact]
    public void A_special_closed_yesterday_produces_no_overnight_spill()
    {
        var weekly = new[]
        {
            Day(DayOfWeek.Friday, Iv(18, 0, 2, 0)),
            Day(DayOfWeek.Saturday, Iv(10, 0, 14, 0))
        };
        var fridayClosed = new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 11), true, Array.Empty<BranchHoursIntervalDto>(), "Private event");
        var hours = Hours(weekly, fridayClosed);
        // Saturday 01:30 PKT (Friday 20:30 UTC): Friday's effective set was the
        // closed marker, so nothing spills — closed, opening Saturday 10:00 PKT.
        var verdict = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(11, 20, 30));
        Assert.False(verdict.IsOpen);
        Assert.Equal(Utc(12, 5), verdict.NextOpeningUtc);
    }

    [Fact]
    public void Ramadan_style_special_date_supports_two_windows()
    {
        var ramadan = new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 9), false,
            new[] { Iv(5, 0, 6, 30), Iv(18, 0, 23, 0) }, "Ramadan");
        var hours = Hours(WeekdaysNineToFive, ramadan);
        // Wednesday 05:30 PKT (00:30 UTC): the sehri window.
        Assert.True(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(9, 0, 30)).IsOpen);
        // Wednesday 12:00 PKT (07:00 UTC): between windows — closed (the weekly
        // 09–17 was replaced by the special set).
        Assert.False(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(9, 7)).IsOpen);
        // Wednesday 19:00 PKT (14:00 UTC): the iftar-to-close window.
        Assert.True(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(9, 14)).IsOpen);
    }

    [Fact]
    public void Next_opening_scans_a_full_seven_days()
    {
        // A2: Monday-only hours, evaluated on Tuesday — the reopening is six days
        // out and must still be found (the old today+tomorrow scan lost it).
        var hours = Hours(new[] { Day(DayOfWeek.Monday, Iv(9, 0, 17, 0)) });
        var tuesday = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(8, 5)); // Tue 10:00 PKT
        Assert.False(tuesday.IsOpen);
        Assert.Equal(Utc(14, 4), tuesday.NextOpeningUtc); // Monday 14th, 09:00 PKT
        // Nothing scheduled at all: no next opening within the window.
        var empty = BranchHoursEvaluator.Evaluate(BranchId, Hours(Array.Empty<BranchDayHoursDto>()), Utc(8, 5));
        Assert.False(empty.IsOpen);
        Assert.Null(empty.NextOpeningUtc);
    }

    [Fact]
    public void A_three_day_eid_break_still_reports_its_reopening()
    {
        var everyDay = Enum.GetValues<DayOfWeek>().Select(d => Day(d, Iv(9, 0, 22, 0))).ToArray();
        var specials = new[]
        {
            new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 11), true, Array.Empty<BranchHoursIntervalDto>(), "Eid"),
            new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 12), true, Array.Empty<BranchHoursIntervalDto>(), "Eid"),
            new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 13), true, Array.Empty<BranchHoursIntervalDto>(), "Eid")
        };
        var hours = Hours(everyDay, specials);
        // Thursday 23:00 PKT (18:00 UTC), after close: the branch reopens Monday
        // 09:00 PKT — four days out, inside the A2 scan.
        var verdict = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(10, 18));
        Assert.False(verdict.IsOpen);
        Assert.Equal(Utc(14, 4), verdict.NextOpeningUtc);
    }

    [Fact]
    public void Evaluation_happens_in_branch_local_time_not_utc()
    {
        // Monday 00:30–06:00 PKT. Sunday 20:00 UTC is already Monday 01:00 in
        // Karachi — a UTC-date implementation would read Sunday and say closed.
        var hours = Hours(new[] { Day(DayOfWeek.Monday, Iv(0, 30, 6, 0)) });
        Assert.True(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(6, 20)).IsOpen);
        // Sunday 18:00 UTC is Sunday 23:00 PKT — still Sunday locally, closed.
        Assert.False(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(6, 18)).IsOpen);
    }

    [Fact]
    public void Unresolvable_timezone_fails_closed_without_throwing()
    {
        var hours = new BranchHoursDto("Not/AZone", WeekdaysNineToFive, Array.Empty<BranchSpecialDateHoursDto>());
        var verdict = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(7, 5));
        Assert.False(verdict.IsOpen);
        Assert.Empty(verdict.TodayIntervals);
        Assert.Null(verdict.NextOpeningUtc);
    }

    [Fact]
    public void Overnight_spill_can_come_from_yesterdays_special_date()
    {
        // Friday weekly is a normal day; Friday's SPECIAL date runs 20:00–03:00,
        // and Saturday has no weekly hours at all.
        var weekly = new[] { Day(DayOfWeek.Friday, Iv(9, 0, 17, 0)) };
        var fridayLate = new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 11), false, new[] { Iv(20, 0, 3, 0) });
        var hours = Hours(weekly, fridayLate);
        // Saturday 02:30 PKT (Friday 21:30 UTC): open on the special date's spill.
        Assert.True(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(11, 21, 30)).IsOpen);
        // Saturday 03:00 PKT sharp (22:00 UTC): the spill has ended — closed.
        Assert.False(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(11, 22)).IsOpen);
    }

    [Fact]
    public void Todays_special_closure_does_not_cut_short_yesterdays_overnight_stint()
    {
        // Pinned semantics (D-050): an overnight interval belongs to the service
        // day it opened on. Saturday's closed marker closes Saturday's own
        // schedule; Friday night's 18:00–02:00 stint still runs to 02:00.
        var weekly = new[] { Day(DayOfWeek.Friday, Iv(18, 0, 2, 0)), Day(DayOfWeek.Saturday, Iv(10, 0, 22, 0)) };
        var saturdayClosed = new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 12), true, Array.Empty<BranchHoursIntervalDto>(), "Eid");
        var hours = Hours(weekly, saturdayClosed);
        // Saturday 01:30 PKT (Friday 20:30 UTC): still open on Friday's stint.
        Assert.True(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(11, 20, 30)).IsOpen);
        // Saturday 12:00 PKT (07:00 UTC): the marker rules the day — closed.
        Assert.False(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(12, 7)).IsOpen);
    }

    [Fact]
    public void The_same_instant_verdicts_differ_across_timezones()
    {
        var schedule = new[] { Day(DayOfWeek.Monday, Iv(0, 30, 6, 0)) };
        var karachi = new BranchHoursDto("Asia/Karachi", schedule, Array.Empty<BranchSpecialDateHoursDto>());
        var dubai = new BranchHoursDto("Asia/Dubai", schedule, Array.Empty<BranchSpecialDateHoursDto>());
        // Sunday 20:00 UTC is Monday 01:00 in Karachi (open) but Monday 00:00 in
        // Dubai (before the 00:30 opening — closed).
        Assert.True(BranchHoursEvaluator.Evaluate(BranchId, karachi, Utc(6, 20)).IsOpen);
        Assert.False(BranchHoursEvaluator.Evaluate(BranchId, dubai, Utc(6, 20)).IsOpen);
    }

    [Fact]
    public void An_opening_on_day_seven_is_inside_the_scan_window()
    {
        // Wednesday-only hours, evaluated Wednesday after close: the next
        // opening is exactly 7 days out. The former A2 window (today + 6)
        // reported null; MVP-20 widened the scan to today + 30 so a
        // month-long special-date closure still reports its reopening, so
        // day seven now reports the following Wednesday 09:00 PKT.
        var hours = Hours(new[] { Day(DayOfWeek.Wednesday, Iv(9, 0, 17, 0)) });
        var verdict = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(9, 13)); // Wed 18:00 PKT
        Assert.False(verdict.IsOpen);
        Assert.Equal(Utc(16, 4), verdict.NextOpeningUtc); // Wed 16th 09:00 PKT
    }

    [Fact]
    public void An_opening_beyond_day_thirty_is_outside_the_scan_window()
    {
        // The MVP-20 boundary itself: Wednesday-only hours with the next
        // four Wednesdays special-closed — the reopening (Wed 2027-01-13)
        // is 35 days after Wed 2026-12-09, past today + 30, so null.
        // With only three Wednesdays closed the reopening is day 28 and
        // IS reported (the month-closure case MVP-20 exists for).
        var weekly = new[] { Day(DayOfWeek.Wednesday, Iv(9, 0, 17, 0)) };
        BranchSpecialDateHoursDto ClosedWed(int month, int day) =>
            new(new DateOnly(2026, month, day), true, Array.Empty<BranchHoursIntervalDto>(), "Closed");
        var threeClosed = Hours(weekly, ClosedWed(12, 16), ClosedWed(12, 23), ClosedWed(12, 30));
        var reopening = BranchHoursEvaluator.Evaluate(BranchId, threeClosed, Utc(9, 13));
        Assert.False(reopening.IsOpen);
        Assert.Equal(new DateTime(2027, 1, 6, 4, 0, 0, DateTimeKind.Utc), reopening.NextOpeningUtc);

        var fourClosed = Hours(weekly,
            ClosedWed(12, 16), ClosedWed(12, 23), ClosedWed(12, 30),
            new BranchSpecialDateHoursDto(new DateOnly(2027, 1, 6), true,
                Array.Empty<BranchHoursIntervalDto>(), "Closed"));
        var verdict = BranchHoursEvaluator.Evaluate(BranchId, fourClosed, Utc(9, 13));
        Assert.False(verdict.IsOpen);
        Assert.Null(verdict.NextOpeningUtc);
    }

    [Fact]
    public void A_sunday_overnight_interval_spills_into_monday()
    {
        var hours = Hours(new[] { Day(DayOfWeek.Sunday, Iv(18, 0, 2, 0)) });
        // Monday 01:30 PKT (Sunday 20:30 UTC): open across the week wrap.
        Assert.True(BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(13, 20, 30)).IsOpen);
    }

    [Fact]
    public void A_spring_forward_gap_opening_boundary_invalidates_the_interval_instead_of_throwing()
    {
        // BL-7 (D-066): America/New_York springs forward on Sunday 2027-03-14 —
        // 02:00 EST jumps to 03:00 EDT, so a 02:30 opening names a local time
        // that never occurs. ConvertTimeToUtc used to throw on it, violating the
        // evaluator's no-throw contract; the interval is now invalid for that
        // day only, and the SAME interval opens normally the following Sunday.
        var hours = new BranchHoursDto("America/New_York",
            new[] { Day(DayOfWeek.Sunday, Iv(2, 30, 5, 0)) }, Array.Empty<BranchSpecialDateHoursDto>());
        // Sunday 01:30 EST (06:30 UTC) on gap day: closed, no exception, and no
        // phantom opening inside the gap — the next opening is the following
        // Sunday's ordinary 02:30 EDT (06:30 UTC), inside the MVP-20
        // thirty-one-day scan window.
        var gapDay = BranchHoursEvaluator.Evaluate(BranchId, hours, new DateTime(2027, 3, 14, 6, 30, 0, DateTimeKind.Utc));
        Assert.False(gapDay.IsOpen);
        Assert.Equal(new DateTime(2027, 3, 21, 6, 30, 0, DateTimeKind.Utc), gapDay.NextOpeningUtc);
        // The interval itself is not dropped: on the following (ordinary)
        // Sunday it opens at 02:30 EDT = 06:30 UTC as usual.
        var nextWeek = BranchHoursEvaluator.Evaluate(BranchId, hours, new DateTime(2027, 3, 21, 6, 0, 0, DateTimeKind.Utc));
        Assert.False(nextWeek.IsOpen);
        Assert.Equal(new DateTime(2027, 3, 21, 6, 30, 0, DateTimeKind.Utc), nextWeek.NextOpeningUtc);
    }

    [Fact]
    public void A_spring_forward_gap_closing_boundary_ends_no_stint_and_does_not_throw()
    {
        // BL-7 (D-066): Saturday 22:00 – Sunday 02:30 overnight, where the 02:30
        // close falls inside the 2027-03-14 gap. At 01:30 EST on Sunday the
        // spill leg would compute that closing boundary — pre-fix it threw; now
        // the interval is treated as not covering and the verdict is closed.
        var hours = new BranchHoursDto("America/New_York",
            new[] { Day(DayOfWeek.Saturday, Iv(22, 0, 2, 30)) }, Array.Empty<BranchSpecialDateHoursDto>());
        var verdict = BranchHoursEvaluator.Evaluate(BranchId, hours, new DateTime(2027, 3, 14, 6, 30, 0, DateTimeKind.Utc));
        Assert.False(verdict.IsOpen);
        Assert.Null(verdict.NextClosingUtc);
    }

    [Fact]
    public void A_normal_dst_day_still_evaluates_in_the_shifted_offset()
    {
        // BL-7 (D-066) companion: gap handling must not disturb ordinary DST-day
        // evaluation. Sunday 2027-03-14 runs on EDT (UTC-4) after 03:00, so a
        // 09:00–17:00 interval is 13:00–21:00 UTC.
        var hours = new BranchHoursDto("America/New_York",
            new[] { Day(DayOfWeek.Sunday, Iv(9, 0, 17, 0)) }, Array.Empty<BranchSpecialDateHoursDto>());
        var open = BranchHoursEvaluator.Evaluate(BranchId, hours, new DateTime(2027, 3, 14, 14, 0, 0, DateTimeKind.Utc)); // 10:00 EDT
        Assert.True(open.IsOpen);
        Assert.Equal(new DateTime(2027, 3, 14, 21, 0, 0, DateTimeKind.Utc), open.NextClosingUtc);
        // 08:30 EDT (12:30 UTC): closed, opening at 09:00 EDT = 13:00 UTC.
        var before = BranchHoursEvaluator.Evaluate(BranchId, hours, new DateTime(2027, 3, 14, 12, 30, 0, DateTimeKind.Utc));
        Assert.False(before.IsOpen);
        Assert.Equal(new DateTime(2027, 3, 14, 13, 0, 0, DateTimeKind.Utc), before.NextOpeningUtc);
    }

    [Fact]
    public void Zero_length_intervals_never_open()
    {
        // Rejected at write time; a hand-built DTO must still not open the branch.
        var hours = Hours(new[] { Day(DayOfWeek.Monday, Iv(9, 0, 9, 0)) });
        var verdict = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(7, 5));
        Assert.False(verdict.IsOpen);
        Assert.Null(verdict.NextOpeningUtc);
    }
    [Fact]
    public void E10_special_date_today_is_flagged_and_effective_intervals_travel()
    {
        // Monday 2026-12-07 special-closed (Eid) over a 9-5 week:
        // verdict closed, today set empty, special flag set.
        var closed = Hours(WeekdaysNineToFive,
            new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 7), true,
                Array.Empty<BranchHoursIntervalDto>(), "Eid"));
        var verdict = BranchHoursEvaluator.Evaluate(BranchId, closed, Utc(7, 5)); // 10:00 PKT
        Assert.False(verdict.IsOpen);
        Assert.True(verdict.TodayHasSpecialHours);
        Assert.Empty(verdict.TodayIntervals);
        Assert.Equal(Utc(8, 4), verdict.NextOpeningUtc); // Tue 09:00 PKT

        // Special replacement hours 17:00-23:00: effective set travels.
        var special = Hours(WeekdaysNineToFive,
            new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 7), false,
                new[] { Iv(17, 0, 23, 0) }, "Ramadan"));
        var evening = BranchHoursEvaluator.Evaluate(BranchId, special, Utc(7, 13)); // 18:00 PKT
        Assert.True(evening.IsOpen);
        Assert.True(evening.TodayHasSpecialHours);
        Assert.False(evening.OpenFromPreviousDay);
        Assert.Equal(Iv(17, 0, 23, 0), Assert.Single(evening.TodayIntervals));
        Assert.Equal(Iv(17, 0, 23, 0), evening.CurrentInterval);

        // Holiday tomorrow is visible today, reason stripped.
        var upcoming = Hours(WeekdaysNineToFive,
            new BranchSpecialDateHoursDto(new DateOnly(2026, 12, 8), true,
                Array.Empty<BranchHoursIntervalDto>(), "Eid"));
        var before = BranchHoursEvaluator.Evaluate(BranchId, upcoming, Utc(7, 5));
        Assert.NotNull(before.UpcomingSpecial);
        Assert.Equal(new DateOnly(2026, 12, 8), before.UpcomingSpecial!.Date);
        Assert.True(before.UpcomingSpecial.IsClosed);
        Assert.Null(before.UpcomingSpecial.Reason);

        // Ordinary day: no special flag.
        var plain = BranchHoursEvaluator.Evaluate(BranchId, Hours(WeekdaysNineToFive), Utc(7, 5));
        Assert.True(plain.IsOpen);
        Assert.False(plain.TodayHasSpecialHours);
    }

    [Fact]
    public void E10_overnight_spill_into_a_closed_today_is_named()
    {
        // Friday 18:00-02:00, Saturday has no hours: Saturday 01:30 PKT
        // (Friday 20:30 UTC) is open on yesterday's stint while today's
        // effective set is empty — spill fields must say so.
        var hours = Hours(new[] { Day(DayOfWeek.Friday, Iv(18, 0, 2, 0)) });
        var spill = BranchHoursEvaluator.Evaluate(BranchId, hours, Utc(11, 20, 30));
        Assert.True(spill.IsOpen);
        Assert.True(spill.OpenFromPreviousDay);
        Assert.Empty(spill.TodayIntervals);
        Assert.Equal(Iv(18, 0, 2, 0), spill.CurrentInterval);
        Assert.Equal(Utc(11, 21), spill.NextClosingUtc);
    }
}
