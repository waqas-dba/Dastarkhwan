using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;

namespace CoreKit.Store.Services;

/// <summary>
/// Composes the Contracts <see cref="BranchHoursDto"/> from stored hours rows —
/// the single grouping rule shared by the management read/write surface
/// (StoreService) and the availability verdict (StoreResolver): weekly rows group
/// by weekday, special rows group by date, and a date whose set contains the
/// closed marker composes to a closed override regardless of anything else (the
/// service never stores a marker beside intervals, but the composition stays
/// total if such rows ever appear). Intervals are ordered by opening time.
/// </summary>
internal static class BranchHoursComposition
{
    public static BranchHoursDto Compose(string timezone, IEnumerable<BranchHours> weekly, IEnumerable<BranchSpecialHours> specials)
    {
        var days = weekly
            .GroupBy(x => x.DayOfWeek)
            .Select(g => new BranchDayHoursDto(g.Key,
                g.OrderBy(x => x.OpenTime).Select(x => new BranchHoursIntervalDto(x.OpenTime, x.CloseTime)).ToArray()))
            .OrderBy(x => (int)x.Day)
            .ToArray();
        var dates = specials
            .GroupBy(x => x.Date)
            .Select(g =>
            {
                var marker = g.FirstOrDefault(x => x.IsClosed);
                return marker is not null
                    ? new BranchSpecialDateHoursDto(g.Key, true, Array.Empty<BranchHoursIntervalDto>(), marker.Reason)
                    : new BranchSpecialDateHoursDto(g.Key, false,
                        g.OrderBy(x => x.OpenTime).Select(x => new BranchHoursIntervalDto(x.OpenTime!.Value, x.CloseTime!.Value)).ToArray(),
                        g.Select(x => x.Reason).FirstOrDefault(r => r is not null));
            })
            .OrderBy(x => x.Date)
            .ToArray();
        return new BranchHoursDto(timezone, days, dates);
    }
}
