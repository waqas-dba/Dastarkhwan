using CoreKit.Store.Contracts;
using CoreKit.Store.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Store.Services;

/// <summary>
/// Branch hours operations (ST-06, STR-FR-018): the weekly schedule and the
/// special-date override sets. Both writes are full replaces of their set,
/// executed under the same disciplines as every branch write (fresh-permission
/// preamble, T-3, store-scoped branch resolution, Closed-store freeze, one staged
/// audit row per actual change). Hours rows carry no concurrency token: a
/// full-replace PUT is last-writer-wins by design (D-050); each changing PUT
/// touches the branch row in the same save so the branch's stamp serializes
/// racing writers, and the save maps both concurrency and unique violations
/// to store.concurrency_conflict (TrySaveHoursAsync). Operational
/// availability is never stored — it is computed from these rows by
/// BranchHoursEvaluator (STR-FR-019); the manual availability override named in
/// STR-FR-018 is deferred (D-050), so this round does not complete that
/// requirement's override clause.
/// </summary>
public sealed partial class StoreService
{
    /// <summary>The abuse bound on a day's shape (D-050): the documented real
    /// patterns need at most three intervals (split shift = 2; a Ramadan special
    /// date = 2); four leaves headroom while keeping the 7-day evaluation scan
    /// and the storefront display list bounded.</summary>
    internal const int MaxIntervalsPerDay = 4;

    public async Task<StoreResult<BranchHoursDto>> GetBranchHoursAsync(Guid branchId, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAsync<BranchHoursDto>(StorePermissionNames.View, fresh: false, ct);
        if (preambleFailure is not null) return preambleFailure;
        var (store, storeFailure) = await BranchStoreAsync<BranchHoursDto>(tenantId, forWrite: false, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<BranchHoursDto>();
        if (await GuardBranchViewAsync<BranchHoursDto>(row.Id, ct) is { } branchGuard) return branchGuard;
        return StoreResult<BranchHoursDto>.Success(await LoadBranchHoursAsync(row, ct));
    }

    public async Task<StoreResult<BranchHoursDto>> UpdateBranchHoursAsync(Guid branchId, UpdateBranchHoursRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchHoursDto>(fresh: true, ct, StorePermissionNames.Manage, StorePermissionNames.BranchManage);
        if (preambleFailure is not null) return preambleFailure;
        if (request?.Days is null) return Fail<BranchHoursDto>("store.validation", "The weekly hours are required.");
        var (store, storeFailure) = await BranchStoreAsync<BranchHoursDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<BranchHoursDto>();
        if (await GuardBranchWriteAsync<BranchHoursDto>(branchId, ct) is { } branchWriteGuard) return branchWriteGuard;
        if (row.Status == StoreBranchStatus.Closed)
            return Fail<BranchHoursDto>("store.invalid_transition", "A Closed branch's hours can no longer be changed.", 409);
        // Shape validation (FluentValidation Stage 4) at the position the former
        // ValidateWeeklyHours call ran: UpdateBranchHoursRequestValidator delegates
        // to that same lifted helper (plus RuleForEach child validators per day),
        // so the checks and messages are unchanged. The stored-specials spill
        // check below reads persisted state and stays here.
        if (await FirstValidationErrorAsync(_updateHoursValidator, request, ct) is { } error)
            return Fail<BranchHoursDto>("store.validation", error);
        // The new week must also stay spill-consistent with the special dates
        // already stored: a special date's own set was validated against the
        // OLD week's spill, and its overnight intervals against the OLD week's
        // following day (independent-review P2-1).
        var storedSpecials = await _db.BranchSpecialHours.Where(x => x.BranchId == row.Id).ToListAsync(ct);
        if (ValidateWeeklyAgainstSpecials(row, request.Days, storedSpecials) is { } spillError)
            return Fail<BranchHoursDto>("store.validation", spillError);

        if (row.Status == StoreBranchStatus.Active
            && !request.Days.Any(d => (d.Intervals?.Count ?? 0) > 0))
            return Fail<BranchHoursDto>("store.incomplete", "An open branch must keep opening hours. Suspend the branch first if you need to remove them.", 409);
        var existing = await _db.BranchHours.Where(x => x.BranchId == row.Id).ToListAsync(ct);
        var desired = request.Days
            .SelectMany(d => (d.Intervals ?? Array.Empty<BranchHoursIntervalDto>())
                .Select(i => (Day: d.Day, i.OpensAt, i.ClosesAt)))
            .ToArray();
        var unchanged = existing.Count == desired.Length && desired.All(d =>
            existing.Any(x => x.DayOfWeek == d.Day && x.OpenTime == d.OpensAt && x.CloseTime == d.ClosesAt));
        if (unchanged) return StoreResult<BranchHoursDto>.Success(await LoadBranchHoursAsync(row, ct));

        // One save = one transaction: the old set, the new set and the audit row
        // land atomically (STR-SEC-016: exactly one audit row per mutation).
        // Touch rotates the branch's concurrency stamp in the same save: hours
        // rows carry no token of their own, so the branch token is what
        // serializes two racing PUTs — the loser fails on the stamp, not on a
        // raw unique violation (see TrySaveHoursAsync).
        _db.BranchHours.RemoveRange(existing);
        foreach (var d in desired)
            _db.BranchHours.Add(new BranchHours
            { Id = Guid.NewGuid(), BranchId = row.Id, DayOfWeek = d.Day, OpenTime = d.OpensAt, CloseTime = d.ClosesAt });
        Touch(row);
        StageBranchAudit(store!, row, "branch.hours_updated", null);
        if (await TrySaveHoursAsync<BranchHoursDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Weekly hours updated for branch {BranchId} of tenant {TenantId}.", row.Id, tenantId);
        return StoreResult<BranchHoursDto>.Success(await LoadBranchHoursAsync(row, ct));
    }

    public async Task<StoreResult<BranchHoursDto>> UpdateBranchSpecialHoursAsync(Guid branchId, UpdateBranchSpecialHoursRequest request, CancellationToken ct = default)
    {
        var (tenantId, preambleFailure) = await BranchPreambleAnyAsync<BranchHoursDto>(fresh: true, ct, StorePermissionNames.Manage, StorePermissionNames.BranchManage);
        if (preambleFailure is not null) return preambleFailure;
        if (request is null) return Fail<BranchHoursDto>("store.validation", "The special-date hours are required.");
        var (store, storeFailure) = await BranchStoreAsync<BranchHoursDto>(tenantId, forWrite: true, ct);
        if (storeFailure is not null) return storeFailure;
        var row = await BranchRowAsync(store!, branchId, ct);
        if (row is null) return BranchNotFound<BranchHoursDto>();
        if (await GuardBranchWriteAsync<BranchHoursDto>(branchId, ct) is { } branchWriteGuard) return branchWriteGuard;
        if (row.Status == StoreBranchStatus.Closed)
            return Fail<BranchHoursDto>("store.invalid_transition", "A Closed branch's hours can no longer be changed.", 409);
        // Shape validation (FluentValidation Stage 4) at the position the former
        // ValidateSpecialHours call ran: UpdateBranchSpecialHoursRequestValidator
        // delegates to that same lifted helper. The write-window and neighbour-spill
        // checks below depend on the branch/persisted state and stay here.
        if (await FirstValidationErrorAsync(_updateSpecialHoursValidator, request, ct) is { } error)
            return Fail<BranchHoursDto>("store.validation", error);
        if (ValidateSpecialDateWindow(row, request.Date) is { } windowError)
            return Fail<BranchHoursDto>("store.validation", windowError);

        // The desired set for the date (addendum A1): one closed marker, the
        // interval rows, or — IsClosed false with no intervals — nothing at all,
        // which clears the override and reverts the date to the weekly schedule.
        var desiredIntervals = request.IsClosed
            ? Array.Empty<BranchHoursIntervalDto>()
            : request.Intervals ?? Array.Empty<BranchHoursIntervalDto>();
        // The date's RESULTING effective set (the new override — or, for a
        // clear, the weekly set the date reverts to) must stay spill-consistent
        // with both neighbouring dates' effective sets (independent-review
        // P2-1): yesterday's overnight spill may not land inside it, and its
        // own overnight intervals may not spill into tomorrow.
        var weeklyRows = await _db.BranchHours.Where(x => x.BranchId == row.Id).ToListAsync(ct);
        var neighbourSpecials = await _db.BranchSpecialHours
            .Where(x => x.BranchId == row.Id
                        && (x.Date == request.Date.AddDays(-1) || x.Date == request.Date.AddDays(1)))
            .ToListAsync(ct);
        if (ValidateSpecialAgainstNeighbours(request, desiredIntervals, weeklyRows, neighbourSpecials) is { } spillError)
            return Fail<BranchHoursDto>("store.validation", spillError);

        var reason = CleanText(request.Reason);
        var existing = await _db.BranchSpecialHours
            .Where(x => x.BranchId == row.Id && x.Date == request.Date).ToListAsync(ct);
        var existingMarker = existing.FirstOrDefault(x => x.IsClosed);
        var unchanged = request.IsClosed
            ? existingMarker is not null && existing.Count == 1 && existingMarker.Reason == reason
            : existingMarker is null
                && existing.Count == desiredIntervals.Count
                && desiredIntervals.All(i => existing.Any(x => x.OpenTime == i.OpensAt && x.CloseTime == i.ClosesAt))
                && existing.All(x => x.Reason == reason);
        if (unchanged) return StoreResult<BranchHoursDto>.Success(await LoadBranchHoursAsync(row, ct));

        _db.BranchSpecialHours.RemoveRange(existing);
        if (request.IsClosed)
        {
            _db.BranchSpecialHours.Add(new BranchSpecialHours
            { Id = Guid.NewGuid(), BranchId = row.Id, Date = request.Date, IsClosed = true, Reason = reason });
        }
        else
        {
            foreach (var i in desiredIntervals)
                _db.BranchSpecialHours.Add(new BranchSpecialHours
                {
                    Id = Guid.NewGuid(), BranchId = row.Id, Date = request.Date, IsClosed = false,
                    OpenTime = i.OpensAt, CloseTime = i.ClosesAt, Reason = reason
                });
        }
        Touch(row);
        StageBranchAudit(store!, row, "branch.special_hours_updated",
            request.IsClosed || desiredIntervals.Count > 0 ? reason : $"Special-hours override cleared for {request.Date:yyyy-MM-dd}.");
        if (await TrySaveHoursAsync<BranchHoursDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Special hours updated for branch {BranchId} of tenant {TenantId} on {Date}.",
            row.Id, tenantId, request.Date);
        return StoreResult<BranchHoursDto>.Success(await LoadBranchHoursAsync(row, ct));
    }

    /// <summary>DELETE one special date: exactly the clear leg of
    /// UpdateBranchSpecialHoursAsync (IsClosed=false, no intervals), so
    /// the fresh store.manage preamble, Closed-branch freeze, write
    /// window, neighbour-spill check, audit row and idempotent no-op
    /// (date never had an override) can never diverge between the PUT
    /// clear and this verb. The date therefore obeys the same window as
    /// a PUT: yesterday through 366 days ahead, branch-local.</summary>
    public async Task<StoreResult<BranchHoursDto>> UpdateBranchSpecialHoursRangeAsync(
        Guid branchId, UpdateBranchSpecialHoursRangeRequest request, CancellationToken ct = default)
    {
        if (request is null)
            return Fail<BranchHoursDto>("store.validation", "The special-date range is required.");
        if (request.EndDate < request.StartDate)
            return Fail<BranchHoursDto>("store.validation", "The end date must be on or after the start date.");
        if (request.EndDate.DayNumber - request.StartDate.DayNumber > 30)
            return Fail<BranchHoursDto>("store.validation", "A range can cover at most 31 days at a time.");
        StoreResult<BranchHoursDto>? last = null;
        for (var date = request.StartDate; date <= request.EndDate; date = date.AddDays(1))
        {
            last = await UpdateBranchSpecialHoursAsync(branchId,
                new UpdateBranchSpecialHoursRequest(date, request.IsClosed, request.Intervals, request.Reason), ct);
            if (!last.IsSuccess) return last;
        }
        return last!;
    }

    public Task<StoreResult<BranchHoursDto>> DeleteBranchSpecialHoursAsync(
        Guid branchId, DateOnly date, CancellationToken ct = default)
        => UpdateBranchSpecialHoursAsync(branchId,
            new UpdateBranchSpecialHoursRequest(date, false,
                Array.Empty<BranchHoursIntervalDto>()), ct);

    /// <summary>
    /// The hours save: TrySaveAsync's concurrency mapping PLUS the unique-
    /// violation mapping (STR-DB-002: a 23505 surfaces as its 409, never a 500).
    /// Touch already serializes writers on the branch stamp, so a unique
    /// violation here means a writer outside this service touched the set —
    /// either way the honest answer is store.concurrency_conflict: reload and
    /// retry against the current set.
    /// </summary>
    private async Task<StoreResult<T>?> TrySaveHoursAsync<T>(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<T>();
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return ConcurrencyConflict<T>();
        }
    }

    /// <summary>
    /// The writable window for a special date, in branch-local days: from
    /// yesterday (its overnight spill may still be live, so it must stay
    /// correctable) to a year ahead. Anything outside is either history a client
    /// could use to rewrite the inputs of past verdicts, or a dead row that
    /// would accumulate forever (ST-06 security pass, S-4).
    /// </summary>
    private string? ValidateSpecialDateWindow(StoreBranch branch, DateOnly date)
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(branch.Timezone, out var zone))
            return "The branch timezone cannot be resolved, so the special date cannot be placed.";
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(UtcNow, zone));
        if (date < localToday.AddDays(-1))
            return $"The special date {date:yyyy-MM-dd} is in the past; only yesterday or a future date may be set.";
        if (date > localToday.AddDays(366))
            return $"The special date {date:yyyy-MM-dd} is more than a year ahead; special dates may be set at most 366 days out.";
        return null;
    }

    // ---------------------------------------------------------------------------
    // Cross-set spill consistency (independent-review P2-1): D-050(d)'s rule —
    // no overlaps after overnight normalization — applies to EFFECTIVE sets, so
    // a write must be checked against the neighbouring dates' effective sets,
    // not only against its own payload. An overnight interval on day D occupies
    // day D+1 until its CloseTime; any interval of D+1's effective set opening
    // before that collides with the spill.
    // ---------------------------------------------------------------------------

    private static IReadOnlyList<BranchHoursIntervalDto> EffectiveIntervals(
        IReadOnlyDictionary<DayOfWeek, IReadOnlyList<BranchHoursIntervalDto>> weekly,
        IReadOnlyDictionary<DateOnly, (bool IsClosed, IReadOnlyList<BranchHoursIntervalDto> Intervals)> specials,
        DateOnly date)
    {
        if (specials.TryGetValue(date, out var special))
            return special.IsClosed ? Array.Empty<BranchHoursIntervalDto>() : special.Intervals;
        return weekly.TryGetValue(date.DayOfWeek, out var day) ? day : Array.Empty<BranchHoursIntervalDto>();
    }

    private static string? SpillConflict(IReadOnlyList<BranchHoursIntervalDto> earlier,
        IReadOnlyList<BranchHoursIntervalDto> later, string earlierLabel, string laterLabel)
    {
        foreach (var interval in earlier)
        {
            if (interval.ClosesAt >= interval.OpensAt) continue; // same-day: no spill
            foreach (var next in later)
                if (next.OpensAt < interval.ClosesAt)
                    return $"The overnight interval ending {interval.ClosesAt} {earlierLabel} overlaps an interval opening {next.OpensAt} {laterLabel}.";
        }
        return null;
    }

    private static Dictionary<DayOfWeek, IReadOnlyList<BranchHoursIntervalDto>> WeeklyMap(
        IEnumerable<BranchHours> rows)
        => rows.GroupBy(x => x.DayOfWeek).ToDictionary(g => g.Key,
            g => (IReadOnlyList<BranchHoursIntervalDto>)g.Select(x => new BranchHoursIntervalDto(x.OpenTime, x.CloseTime)).ToArray());

    private static Dictionary<DayOfWeek, IReadOnlyList<BranchHoursIntervalDto>> WeeklyMap(
        IReadOnlyList<BranchDayHoursDto> days)
        => days.ToDictionary(d => d.Day,
            d => (IReadOnlyList<BranchHoursIntervalDto>)(d.Intervals ?? Array.Empty<BranchHoursIntervalDto>()));

    private static Dictionary<DateOnly, (bool, IReadOnlyList<BranchHoursIntervalDto>)> SpecialMap(
        IEnumerable<BranchSpecialHours> rows)
        => rows.GroupBy(x => x.Date).ToDictionary(g => g.Key, g =>
            g.Any(x => x.IsClosed)
                ? (true, (IReadOnlyList<BranchHoursIntervalDto>)Array.Empty<BranchHoursIntervalDto>())
                : (false, (IReadOnlyList<BranchHoursIntervalDto>)g.Where(x => x.OpenTime is not null)
                    .Select(x => new BranchHoursIntervalDto(x.OpenTime!.Value, x.CloseTime!.Value)).ToArray()));

    private string? ValidateWeeklyAgainstSpecials(StoreBranch branch,
        IReadOnlyList<BranchDayHoursDto> days, List<BranchSpecialHours> storedSpecials)
    {
        if (storedSpecials.Count == 0) return null;
        var weekly = WeeklyMap(days);
        var specials = SpecialMap(storedSpecials);
        // Only specials whose spill interactions can still be evaluated matter:
        // from branch-local yesterday forward (the same horizon the write
        // window enforces for new specials).
        var horizon = TimeZoneInfo.TryFindSystemTimeZoneById(branch.Timezone, out var zone)
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(UtcNow, zone)).AddDays(-1)
            : DateOnly.MinValue;
        foreach (var date in specials.Keys.Where(d => d >= horizon).OrderBy(d => d))
        {
            if (SpillConflict(EffectiveIntervals(weekly, specials, date.AddDays(-1)),
                    EffectiveIntervals(weekly, specials, date),
                    $"on {date.AddDays(-1):yyyy-MM-dd}", $"on {date:yyyy-MM-dd}") is { } into) return into;
            if (SpillConflict(EffectiveIntervals(weekly, specials, date),
                    EffectiveIntervals(weekly, specials, date.AddDays(1)),
                    $"on {date:yyyy-MM-dd}", $"on {date.AddDays(1):yyyy-MM-dd}") is { } outOf) return outOf;
        }
        return null;
    }

    private static string? ValidateSpecialAgainstNeighbours(UpdateBranchSpecialHoursRequest request,
        IReadOnlyList<BranchHoursIntervalDto> desiredIntervals,
        List<BranchHours> weeklyRows, List<BranchSpecialHours> neighbourSpecials)
    {
        var weekly = WeeklyMap(weeklyRows);
        var specials = SpecialMap(neighbourSpecials);
        // The date's resulting effective set: the marker (empty), the submitted
        // intervals, or — for a clear — the weekly set the date reverts to.
        IReadOnlyList<BranchHoursIntervalDto> resulting = request.IsClosed
            ? Array.Empty<BranchHoursIntervalDto>()
            : desiredIntervals.Count > 0
                ? desiredIntervals
                : weekly.TryGetValue(request.Date.DayOfWeek, out var day) ? day : Array.Empty<BranchHoursIntervalDto>();
        if (SpillConflict(EffectiveIntervals(weekly, specials, request.Date.AddDays(-1)), resulting,
                $"on {request.Date.AddDays(-1):yyyy-MM-dd}", $"on {request.Date:yyyy-MM-dd}") is { } into) return into;
        if (SpillConflict(resulting, EffectiveIntervals(weekly, specials, request.Date.AddDays(1)),
                $"on {request.Date:yyyy-MM-dd}", $"on {request.Date.AddDays(1):yyyy-MM-dd}") is { } outOf) return outOf;
        return null;
    }

    private async Task<BranchHoursDto> LoadBranchHoursAsync(StoreBranch branch, CancellationToken ct)
    {
        var weekly = await _db.BranchHours.AsNoTracking().Where(x => x.BranchId == branch.Id).ToListAsync(ct);
        var specials = await _db.BranchSpecialHours.AsNoTracking().Where(x => x.BranchId == branch.Id).ToListAsync(ct);
        var hours = BranchHoursComposition.Compose(branch.Timezone, weekly, specials);
        // Q-11: every owner hours read (and write read-back) carries the
        // backend status verdict: schedule leg on the server clock plus
        // the plan leg, so owner surfaces never recompute open/closed
        // from the device clock or miss the plan leg.
        var now = UtcNow;
        var verdict = BranchHoursEvaluator.Evaluate(branch.Id, hours, now);
        var planPaused = await _entitlements.GetPlanPausedAsync(branch.TenantId, ct);
        return hours with
        {
            Status = new BranchOwnerStatusDto(verdict.IsOpen, planPaused,
                verdict.IsOpen ? null : verdict.NextOpeningUtc,
                verdict.IsOpen ? verdict.NextClosingUtc : null,
                now),
        };
    }

    // ---------------------------------------------------------------------------
    // Hours validation (spec §D.12 workflow 8: "intervals non-overlapping after
    // overnight normalization"). An interval normalizes to the span
    // [OpensAt, OpensAt + duration) in minutes from the day's midnight, where
    // duration wraps past 24:00 for overnight intervals — so an 18:00–02:00
    // interval occupies [1080, 1560) and collides with anything reaching into
    // that span, including the early hours of the NEXT day's own schedule.
    // ---------------------------------------------------------------------------

    // Internal since FluentValidation Stage 4: UpdateBranchHoursRequestValidator
    // delegates to this lifted helper verbatim (ordering, caps and the cross-day
    // overnight-spill checks can never diverge from the former inline check).
    internal static string? ValidateWeeklyHours(IReadOnlyList<BranchDayHoursDto> days)
    {
        if (days.Any(d => d is null)) return "The weekly hours may not contain empty day entries.";
        // An undefined weekday (reachable as a numeric enum over the wire) would
        // otherwise be written by the string conversion as "99" and surface as
        // an unmapped check-constraint failure — a 500, not a validation error.
        if (days.Any(d => !Enum.IsDefined(d.Day))) return "The weekly hours contain an unrecognized weekday.";
        if (days.Count > 7) return "The weekly hours may carry at most one entry per weekday.";
        if (days.Select(d => d.Day).Distinct().Count() != days.Count)
            return "The weekly hours may carry at most one entry per weekday.";
        foreach (var day in days)
            if (ValidateIntervalSet(day.Intervals, $"on {day.Day}") is { } error) return error;
        // Overnight spill versus the next weekday's own early intervals: an
        // interval closing at 02:00 occupies the next day until 02:00, so a next
        // day interval opening before 02:00 would overlap it.
        foreach (var day in days)
        {
            var next = days.FirstOrDefault(d => d.Day == (DayOfWeek)(((int)day.Day + 1) % 7));
            if (next is null) continue;
            foreach (var interval in day.Intervals ?? Array.Empty<BranchHoursIntervalDto>())
            {
                if (interval.ClosesAt >= interval.OpensAt) continue; // same-day: no spill
                foreach (var nextInterval in next.Intervals ?? Array.Empty<BranchHoursIntervalDto>())
                    if (nextInterval.OpensAt < interval.ClosesAt)
                        return $"The overnight interval ending {interval.ClosesAt} on {day.Day} overlaps an interval opening {nextInterval.OpensAt} on {next.Day}.";
            }
        }
        return null;
    }

    // Internal since FluentValidation Stage 4: UpdateBranchSpecialHoursRequestValidator delegates to it verbatim.
    internal static string? ValidateSpecialHours(UpdateBranchSpecialHoursRequest request)
    {
        if (request.Intervals is not null && request.Intervals.Any(i => i is null))
            return "The special-date hours may not contain empty intervals.";
        if (CleanText(request.Reason) is { Length: > 160 })
            return "The special-hours reason must be at most 160 characters.";
        if (request.IsClosed)
            return request.Intervals is { Count: > 0 }
                ? "A closed special date carries no intervals; submit either the closed marker or an interval set, not both."
                : null;
        return ValidateIntervalSet(request.Intervals, $"on {request.Date:yyyy-MM-dd}");
    }

    // Internal since FluentValidation Stage 4: BranchDayHoursDtoValidator delegates to it verbatim.
    internal static string? ValidateIntervalSet(IReadOnlyList<BranchHoursIntervalDto>? intervals, string where)
    {
        if (intervals is null) return null;
        if (intervals.Any(i => i is null)) return $"The intervals {where} may not contain empty entries.";
        if (intervals.Count > MaxIntervalsPerDay)
            return $"At most {MaxIntervalsPerDay} intervals may be set {where}.";
        if (intervals.Select(i => i.OpensAt).Distinct().Count() != intervals.Count)
            return $"Two intervals {where} may not start at the same time.";
        foreach (var interval in intervals)
            if (interval.OpensAt == interval.ClosesAt)
                return $"An interval {where} may not open and close at the same time ({interval.OpensAt}); there is no 24-hour encoding — split the day into intervals instead.";
        var spans = intervals
            .Select(i => (Start: i.OpensAt.ToTimeSpan().TotalMinutes,
                          End: i.OpensAt.ToTimeSpan().TotalMinutes + DurationMinutes(i)))
            .OrderBy(s => s.Start).ToArray();
        for (var k = 1; k < spans.Length; k++)
            if (spans[k].Start < spans[k - 1].End)
                return $"Intervals {where} may not overlap.";
        return null;
    }

    private static double DurationMinutes(BranchHoursIntervalDto interval)
    {
        var duration = (interval.ClosesAt - interval.OpensAt).TotalMinutes;
        return duration > 0 ? duration : duration + 24 * 60;
    }
}
