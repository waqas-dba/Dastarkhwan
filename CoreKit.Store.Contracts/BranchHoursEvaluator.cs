namespace CoreKit.Store.Contracts;

/// <summary>
/// The pure hours evaluator (ST-06, STR-FR-018, spec §D.8): one implementation of
/// the open/closed logic, shared by Store and every future consumer (Order,
/// storefront) so timezone, overnight and special-date handling can never diverge
/// between modules. It is a static, side-effect-free function over the Contracts
/// DTOs: the caller supplies the UTC instant, evaluation happens in the branch's
/// own timezone, and lifecycle composition (a non-Active branch is closed
/// regardless of schedule) is the caller's layer, not this one.
///
/// Rules, pinned by the H-group tests:
///  - The effective set for a branch-local date is that date's special-date
///    override when one exists (a closed marker means an empty set), otherwise
///    the weekly intervals for the date's weekday; a weekday with no intervals
///    is a closed day. The spill leg is independent of TODAY's set: an overnight
///    interval belongs to the service day it OPENED on, so a special-closed
///    marker on today does not cut short a stint that began yesterday (the
///    §D.8 formula composes yesterday's effective set unconditionally; pinned
///    by test, D-050).
///  - An interval is open-inclusive / close-exclusive. ClosesAt later than
///    OpensAt is a same-day interval; ClosesAt earlier than OpensAt is overnight
///    and closes after local midnight. Yesterday's effective set contributes its
///    overnight spill: an overnight interval from yesterday still covers the
///    early hours of today. An interval with OpensAt == ClosesAt never opens
///    (rejected at write time; ignored here defensively).
///  - While open, the verdict carries the current stint's closing instant and no
///    next opening (the field would be ambiguous). While closed, the next
///    opening is the first interval start found scanning the branch-local today
///    plus the following thirty days (MVP-20: a month-long closure entered as a
///    special-date range must still report its reopening), or null when
///    nothing opens within 31 days.
///  - An unresolvable timezone id fails CLOSED (no open verdict, no throw): the
///    DTO is constructible by any consumer, so its timezone cannot be trusted.
///  - An interval boundary falling in a spring-forward DST gap (a local time
///    that never occurs) invalidates that interval for that day instead of
///    throwing (BL-7): the evaluator never throws for any stored schedule or
///    timezone.
/// </summary>
public static class BranchHoursEvaluator
{
    public static BranchAvailabilityDto Evaluate(Guid branchId, BranchHoursDto hours, DateTime utcInstant)
    {
        var closed = new BranchAvailabilityDto(branchId, false, Array.Empty<BranchHoursIntervalDto>(), null, null);
        if (hours is null || hours.Timezone is null
            || !TimeZoneInfo.TryFindSystemTimeZoneById(hours.Timezone, out var zone))
            return closed;

        var utc = DateTime.SpecifyKind(utcInstant, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
        var today = DateOnly.FromDateTime(local);
        var now = TimeOnly.FromDateTime(local);
        var todayIntervals = EffectiveSet(hours, today);
        // E-10: a special override governing today is display truth the
        // verdict carries (its Reason never travels).
        var todaySpecial = hours.SpecialDates?.Any(x => x.Date == today) == true;
        // E-10: next special date after today (Reason stripped — operator
        // free text never travels publicly).
        var upcomingSpecial = hours.SpecialDates?
            .Where(x => x.Date > today)
            .OrderBy(x => x.Date)
            .Select(x => new BranchSpecialDateHoursDto(x.Date, x.IsClosed,
                x.IsClosed ? Array.Empty<BranchHoursIntervalDto>() : Valid(x.Intervals)))
            .FirstOrDefault();

        // Open? Today's own intervals first (same-day leg, or the evening leg of
        // an overnight interval that closes tomorrow), then yesterday's overnight
        // spill (the early-morning leg of an interval that opened yesterday).
        // Sets are walked in opening order so that even a hand-built DTO with
        // overlapping intervals (impossible from stored data — the write path
        // forbids them) yields a deterministic verdict.
        DateTime? closingUtc = null;
        BranchHoursIntervalDto? currentInterval = null;
        var openFromPreviousDay = false;
        foreach (var interval in Sorted(todayIntervals))
        {
            if (interval.ClosesAt > interval.OpensAt)
            {
                if (now >= interval.OpensAt && now < interval.ClosesAt)
                {
                    closingUtc = LocalToUtc(zone, today, interval.ClosesAt);
                    if (closingUtc is not null) currentInterval = interval;
                }
            }
            else if (interval.ClosesAt < interval.OpensAt && now >= interval.OpensAt)
            {
                closingUtc = LocalToUtc(zone, today.AddDays(1), interval.ClosesAt);
                if (closingUtc is not null) currentInterval = interval;
            }
            if (closingUtc is not null) break;
        }
        if (closingUtc is null)
        {
            foreach (var interval in Sorted(EffectiveSet(hours, today.AddDays(-1))))
            {
                if (interval.ClosesAt < interval.OpensAt && now < interval.ClosesAt)
                {
                    closingUtc = LocalToUtc(zone, today, interval.ClosesAt);
                    if (closingUtc is not null)
                    {
                        // E-10 spill semantics: still serving yesterday's
                        // stint even when today's effective set is empty
                        // (closed/special-closed today).
                        currentInterval = interval;
                        openFromPreviousDay = true;
                        break;
                    }
                }
            }
        }
        if (closingUtc is not null)
            return new BranchAvailabilityDto(branchId, true, Sorted(todayIntervals), null, closingUtc,
                todaySpecial, openFromPreviousDay, currentInterval, upcomingSpecial);

        // Closed: the next opening is the first interval start strictly after the
        // evaluated instant within the 31-day forward scan (today + 30). An interval
        // starting exactly at the instant would have evaluated open above, so a
        // strict comparison cannot skip a real opening.
        for (var offset = 0; offset < 31; offset++)
        {
            var date = today.AddDays(offset);
            foreach (var interval in EffectiveSet(hours, date).OrderBy(x => x.OpensAt))
            {
                var openingUtc = LocalToUtc(zone, date, interval.OpensAt);
                if (openingUtc is { } opening && opening > utc)
                    return new BranchAvailabilityDto(branchId, false, Sorted(todayIntervals), opening, null,
                        todaySpecial, UpcomingSpecial: upcomingSpecial);
            }
        }
        return new BranchAvailabilityDto(branchId, false, Sorted(todayIntervals), null, null,
            todaySpecial, UpcomingSpecial: upcomingSpecial);
    }

    /// <summary>The effective interval set for one branch-local date: the date's
    /// special override when present (closed marker ⇒ empty), else the weekly
    /// intervals for the date's weekday. Invalid zero-length intervals are dropped
    /// defensively — the write path rejects them, but the DTO is public.</summary>
    private static IReadOnlyList<BranchHoursIntervalDto> EffectiveSet(BranchHoursDto hours, DateOnly date)
    {
        var special = hours.SpecialDates?.FirstOrDefault(x => x.Date == date);
        if (special is not null)
            return special.IsClosed
                ? Array.Empty<BranchHoursIntervalDto>()
                : Valid(special.Intervals);
        var weekly = hours.Weekly?.FirstOrDefault(x => x.Day == date.DayOfWeek);
        return weekly is null ? Array.Empty<BranchHoursIntervalDto>() : Valid(weekly.Intervals);
    }

    private static IReadOnlyList<BranchHoursIntervalDto> Valid(IReadOnlyList<BranchHoursIntervalDto>? intervals)
        => intervals is null
            ? Array.Empty<BranchHoursIntervalDto>()
            : intervals.Where(x => x.OpensAt != x.ClosesAt).ToArray();

    private static IReadOnlyList<BranchHoursIntervalDto> Sorted(IReadOnlyList<BranchHoursIntervalDto> intervals)
        => intervals.OrderBy(x => x.OpensAt).ToArray();

    /// <summary>Converts one interval boundary to UTC, or null when the boundary
    /// names a branch-local time that never occurs — a spring-forward (DST) gap
    /// (BL-7, D-066). ConvertTimeToUtc THROWS for such a time, which violated
    /// this evaluator's fail-closed/no-throw contract for non-PK timezones. A
    /// boundary inside the gap invalidates its interval for that day: the
    /// interval is treated as not covering (a closing boundary that never
    /// happens cannot close a stint, an opening boundary that never happens
    /// never opens one), and evaluation continues with the remaining intervals
    /// instead of throwing.</summary>
    private static DateTime? LocalToUtc(TimeZoneInfo zone, DateOnly date, TimeOnly time)
    {
        var local = new DateTime(date, time);
        return zone.IsInvalidTime(local) ? null : TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}
