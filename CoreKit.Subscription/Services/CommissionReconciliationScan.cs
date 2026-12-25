using System.Globalization;
using System.Text.RegularExpressions;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// BILL-11 reconciliation scan result (BILL-02 §15): counts and
/// ages only — no tenant names, order numbers or payloads ever
/// leave the scan. ReconciliationIssues is the sum of the §15
/// integrity categories (a)–(e): missing accrual/exception,
/// accrual+exception coexistence, statement footing, negative
/// credit balances, rate overlaps, plus aged-deferred orders
/// (deferred completions older than the 35-day window — a flag
/// pause or sweep outage that long must surface as an issue,
/// not sit in a deferred count nobody alarms on). The
/// categories count disjoint entity kinds (an order cannot be
/// both missing and coexisting; aged-deferred orders are by
/// definition not counted missing), so the sum is the
/// distinct-issue count; footing sub-legs can in principle name
/// the same tampered row twice, which only overstates an
/// already-alarming number. When the order-facts port is
/// unregistered, or the paging budget left tenants unscanned,
/// the missing-orders leg is unknown (MissingOrders null when
/// the port is absent, MissingOrdersUnknown true in both
/// cases; a partial count is a lower bound, never a false zero
/// dressed as proof). MissingScanTruncated says the bounded
/// paging did not examine the whole window, so counts are
/// lower bounds even when every tenant was visited.
/// MissingOrdersDeferred counts in-interval completions with
/// neither accrual nor exception that are not yet missing:
/// flag-off tenants (cursor-held catch-up), completions the
/// sweep has not examined yet (after the processed-through
/// cursor), and completions inside the deferred-recheck zone
/// within 24h of becoming examinable — max(completion, first
/// scan observation of the tenant's flag on) — so a flag
/// re-enable backlog defers for its catch-up grace however
/// old the completions are (BILL-11 alarm-accuracy P2-1).
/// </summary>
public sealed record CommissionReconciliationResult(
    DateTime ScannedAtUtc,
    int? MissingOrders,
    int MissingOrdersDeferred,
    int AgedDeferredOrders,
    bool MissingScanTruncated,
    bool MissingOrdersUnknown,
    int CoexistenceOrders,
    int FootingIssues,
    int StatementsChecked,
    int NegativeCreditTenants,
    int RateOverlapIssues,
    int MultipleOpenRateScopes,
    int ReconciliationIssues,
    int OpenExceptions,
    int OpenExceptionsOver24h,
    double? OldestOpenExceptionAgeHours,
    double? OldestUnstatementedAccrualAgeHours,
    int StatementGenerationStaleTenants,
    int SweepFailures,
    double? OldestSweepErrorAgeHours,
    double? SweepCursorLagHours,
    int WaitingRefunds,
    double? OldestWaitingRefundAgeHours,
    int PoisonCount,
    int RateDecreases24h,
    int RateClears24h,
    int Waives24h,
    int LargeManualAdjustments24h);

/// <summary>
/// Last-scan snapshot (singleton): the worker's daily scan
/// publishes here and the queue-counts/attention health fields
/// read it, so a hot platform read never runs the scan itself.
/// ScannedAtUtc rides the DTOs so "zero because never scanned"
/// (null) is distinguishable from "zero because clean".
/// Staleness: the worker stamps success only — a successful
/// scan repeats after 24h, a failed scan retries after 1h — so
/// in steady state the snapshot is at most ~24h old plus scan
/// duration, and it can only grow older while scans keep
/// failing, which ScannedAtUtc itself shows. Single-instance
/// assumption: the snapshot is per-process memory; with more
/// than one API/worker instance each process publishes its own
/// scan and a read may land on an instance whose last scan is
/// older (still bounded by the same cadence per instance, and
/// ScannedAtUtc names the truth). Moving to a shared snapshot
/// row is a BILL-12 candidate if the deployment scales out.
/// </summary>
public sealed class CommissionReconciliationSnapshot
{
    private volatile CommissionReconciliationResult? _last;
    public CommissionReconciliationResult? Last => _last;
    public void Publish(CommissionReconciliationResult result) => _last = result;

    // BILL-11 alarm-accuracy P2-1: first scan observation of
    // each tenant's commission flag on, the examinable-time
    // anchor for the deferred-recheck grace. The flag
    // evaluator answers only the current boolean — no
    // enablement history exists to read — so the scan
    // remembers when it first saw the flag on; observing it
    // off clears the stamp, so an off→on cycle observed by
    // the scan restarts the grace at re-enable. Residuals,
    // bounded and deliberate: an off→on cycle entirely
    // between scans is invisible (the old stamp stands, and
    // completions from the off window can alarm once they
    // are 24h old), and a process restart forgets every
    // stamp (the next scan re-stamps, deferring recheck-zone
    // candidates one extra grace cycle — a bounded
    // false-negative, never a false alarm). The map is
    // bounded (BILL-11 O3): entries track first- and
    // last-observed; a tenant not observed on for over 370d
    // is evicted on a daily sweep (its next observation
    // re-stamps, the same bounded grace restart as a process
    // restart), and a hard cap evicts oldest-last-observed
    // first, so churned tenants cannot grow it without limit.
    private const int MaxFlagStamps = 10_000;
    private static readonly TimeSpan FlagStampRetention =
        TimeSpan.FromDays(370);
    private readonly object _flagGate = new();
    private readonly Dictionary<Guid, (DateTime First, DateTime Last)>
        _flagOnObservedAtUtc = new();
    private DateTime _lastFlagEvictionSweepUtc = DateTime.MinValue;

    internal DateTime ObserveFlagOn(Guid tenantId, DateTime nowUtc)
    {
        lock (_flagGate)
        {
            if (nowUtc - _lastFlagEvictionSweepUtc >= TimeSpan.FromDays(1))
            {
                _lastFlagEvictionSweepUtc = nowUtc;
                var stale = _flagOnObservedAtUtc
                    .Where(x => nowUtc - x.Value.Last > FlagStampRetention)
                    .Select(x => x.Key).ToList();
                foreach (var key in stale)
                    _flagOnObservedAtUtc.Remove(key);
            }
            if (_flagOnObservedAtUtc.TryGetValue(tenantId, out var stamp))
            {
                _flagOnObservedAtUtc[tenantId] = (stamp.First,
                    nowUtc > stamp.Last ? nowUtc : stamp.Last);
                return stamp.First;
            }
            while (_flagOnObservedAtUtc.Count >= MaxFlagStamps)
                _flagOnObservedAtUtc.Remove(_flagOnObservedAtUtc
                    .MinBy(x => x.Value.Last).Key);
            _flagOnObservedAtUtc[tenantId] = (nowUtc, nowUtc);
            return nowUtc;
        }
    }

    internal void ObserveFlagOff(Guid tenantId)
    {
        lock (_flagGate) _flagOnObservedAtUtc.Remove(tenantId);
    }
}

/// <summary>
/// BILL-11 (BILL-02 §15) commission reconciliation scan:
/// attention-first operational health, read-only by construction
/// (no writes, no auto-repair, no tenant alerts — the double-alert
/// dedupe is structural: the scan cannot alert anyone). Run by
/// SubscriptionLifecycleWorker on a 24h throttle (first pass
/// immediate, failure retry after 1h, isolated from the
/// lifecycle pass so a persistent lifecycle failure cannot
/// starve it); the method is reusable as-is by a pre-statement
/// caller, but generate-due deliberately does not call it — a
/// global bounded scan on the per-tenant generation path would
/// tax every statement for a daily-cadence check.
///
/// Bounds (exact): missing-orders window per tenant is
/// [max(now−35d, earliest overlapping interval From), now−1h],
/// extended back to the sweep hold cursor (cap now−370d) when
/// the hold is older than 35d, so deferred completions cannot
/// age out of sight while the flag is off; the 1h tail is
/// sweep grace. Paging is tenant-scoped through the facts
/// port's per-tenant leg with per-tenant budget fairness:
/// total budget 50,000 history rows per scan, per-tenant
/// budget clamp(50,000 / tenants-with-intervals, 200, 2,000)
/// spent recent slice first — half the budget on
/// [now−3d, end], then the remainder on the disjoint window
/// slice [window start, now−3d) oldest-first (aged/deferred
/// visibility), then any budget the window slice did not
/// spend rolls back into a recent-slice extension continuing
/// its keyset, so no row is paged twice and duplicates never
/// consume budget (BILL-11 alarm-accuracy P2-2: 300 orders in
/// the last 3d on a 500 budget are all examined, not 250
/// recent + 250 duplicates). Order-id dedupe across slices
/// stays as belt-and-braces; pages of 200. At 100 tenants
/// that is 500 rows/tenant. A tenant exceeding its budget
/// sets MissingScanTruncated (counts become lower bounds,
/// never silent).
///
/// Detection-lag bound (P2-3, stated honestly): both slices
/// page oldest-first — the facts port has no descending leg,
/// and adding one crosses the Orders reader contract, so the
/// recent slice is not newest-first. A missing order from
/// yesterday is counted in the same scan only when the
/// tenant's completions in [now−3d, that order] fit the
/// recent examined budget (half the per-tenant budget plus
/// any window leftover rolled back). A tenant completing
/// more than that in 3 days leaves its newest completions
/// unexamined this scan; they age into the window slice,
/// which reaches them only if its oldest-first budget gets
/// there. At sustained over-budget volume an individual
/// missing order may therefore never be counted while the
/// overload persists — detection in that regime is the
/// truncated/unknown alarm itself (counts are labelled lower
/// bounds), not a per-order count, until volume drops or
/// the budget rises.
///
/// Above 250 tenants the per-tenant floor (200) would exceed
/// the total budget, so tenant visit order is a stable hash
/// order rotated daily by 250 places (total budget ÷ floor)
/// and tenants the total budget cannot reach set both
/// truncated and unknown. With a stable tenant set and every
/// tenant consuming the floor, the visited window advances
/// 250 places a day: no tenant is unscanned two consecutive
/// days at ≤500 tenants, and every tenant is visited at
/// least once per ceil(tenants/250) days (P2-3; the previous
/// hash-of-id-and-date order decorrelated so weakly that
/// most of the unscanned tail repeated next day). Tenants
/// consuming less than the floor only let the window reach
/// further. Live and Shadow intervals both count
/// (completed-in-interval, §15); outside-interval completions
/// are terminal skips, never issues.
///
/// Missing vs deferred (cursor semantics): the sweep persists
/// two positions — hold ("completed-orders", before the first
/// deferred row) and scan-ahead ("completed-orders-ahead",
/// furthest history examined) — each a (timestamp, order id)
/// keyset position, compared as such (P2-1): a candidate at
/// the cursor timestamp is decided only when its id is at or
/// before the cursor id; when the legacy scan-ahead cursor
/// row carries no id, an exact-timestamp boundary candidate
/// cannot be proven examined, so it is deferred for as long
/// as that cursor stays id-less (BILL-11 O2) — never missing
/// on timestamp alone, however old the flag-on observation
/// or the completion, until a sweep rewrites the cursor with
/// LastId and the id comparison decides it. The deferral is
/// bounded, not permanent silence: once the candidate ages
/// past the 35-day window it counts as aged-deferred (an
/// issue) even while still id-less, so a sweep that never
/// rewrites the cursor alarms through that leg instead. A
/// flag-on completion with no accrual/exception at or before
/// the hold position is missing (the sweep examined and
/// decided it); after the scan-ahead position it is deferred
/// (unexamined — an order completing during a sweep outage
/// is not missing until catch-up passes it). Inside the
/// deferred-recheck zone (hold &lt; candidate ≤ scan-ahead)
/// the grace is examinable-age, not completion-age: deferred
/// until 24h after max(completion, first scan observation of
/// the tenant's flag on), then missing — a flag-off backlog
/// re-enabled today defers for its catch-up however old the
/// completions are, genuine loss behind another tenant's
/// deferred head alarms within ~24h of becoming examinable,
/// and the hold cursor passing the candidate alarms sooner
/// (decided zone). Flag state is observed for every
/// interval tenant each scan so the stamp tracks re-enable
/// even for budget-unscanned tenants; without a snapshot
/// (partial composition) no observation memory exists and
/// the grace falls back to completion + 24h. Flag-off
/// completions are always deferred; deferred completions
/// older than 35d count as aged-deferred issues. No cursor
/// row at all (sweep never ran) defers everything and counts
/// as a sweep failure when any interval exists; a cursor row
/// that exists with a null timestamp is a broken cursor and
/// likewise counts as a sweep failure (per such row, unless
/// the row already carries a LastError counted as one), with
/// the usable position of the pair still driving
/// classification and cursor lag.
///
/// Statement footing checks the latest 1,000 statements
/// (IssuedAtUtc desc, Id desc tiebreak) claimed sums against
/// stored totals plus global orphan/cross-tenant/shadow-claim
/// counts. Credit and footing aggregates run server-side on
/// PostgreSQL (GroupBy/Sum in the database; only aggregate
/// rows cross), with a portable in-memory projection fallback
/// on SQLite whose decimal columns cannot aggregate — the
/// predicates are identical either way. Scan duration is
/// bounded by the paging budget above plus these aggregates;
/// no leg projects a full ledger into memory on PostgreSQL.
/// </summary>
public sealed class CommissionReconciliationScan(
    SubscriptionDbContext db, TimeProvider time,
    ICommissionOrderFactsPort? facts = null,
    IFeatureFlagEvaluator? flags = null,
    CommissionReconciliationSnapshot? snapshot = null)
{
    /// <summary>Coordinator threshold (§15 large manual
    /// adjustment event): strictly above Rs 10,000.</summary>
    public const decimal LargeManualAdjustmentThreshold = 10_000m;

    private const int FactsPageSize = 200;
    private const int TotalHistoryBudget = 50_000;
    private const int MinPerTenantBudget = 200;
    private const int MaxPerTenantBudget = 2_000;
    private const int MaxStatementsChecked = 1_000;
    private static readonly TimeSpan MissingWindow = TimeSpan.FromDays(35);
    private static readonly TimeSpan DeferredWindowCap = TimeSpan.FromDays(370);
    private static readonly TimeSpan RecentSlice = TimeSpan.FromDays(3);
    private static readonly TimeSpan SweepGrace = TimeSpan.FromHours(1);
    private static readonly TimeSpan RecheckGrace = TimeSpan.FromHours(24);
    private static readonly TimeSpan AgeingBound = TimeSpan.FromHours(24);

    private DateTime UtcNow => time.GetUtcNow().UtcDateTime;
    private bool ServerSide => CommissionMoneyAggregates.ServerSide(db);

    public async Task<CommissionReconciliationResult> ScanAsync(
        CancellationToken ct = default)
    {
        var now = UtcNow;
        var dayAgo = now - AgeingBound;

        // Sync states first: the missing leg needs the sweep
        // cursors, the health leg needs errors/lag.
        var syncStates = await db.CommissionSyncStates
            .IgnoreQueryFilters().AsNoTracking()
            .Select(x => new SyncRow(x.Stream, x.LastTimestampUtc,
                x.LastId, x.UpdatedAtUtc, x.LastError))
            .ToListAsync(ct);
        var hold = syncStates.FirstOrDefault(x => x.Stream == "completed-orders");
        var ahead = syncStates.FirstOrDefault(x => x.Stream == "completed-orders-ahead");

        var missingLeg = await MissingOrdersAsync(
            now, PositionOf(hold), PositionOf(ahead) ?? PositionOf(hold), ct);

        // (b) §5.4 coexistence: accrual + Open/Waived exception.
        var coexistence = await db.CommissionExceptions
            .IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => (x.Status == "Open" || x.Status == "Waived")
                && db.CommissionAccruals.IgnoreQueryFilters()
                    .Any(a => a.OrderId == x.OrderId), ct);

        var (footing, statementsChecked) = await FootingAsync(ct);
        var negativeCreditTenants = await NegativeCreditTenantsAsync(ct);
        var (rateOverlaps, multipleOpenScopes) = await RateOverlapsAsync(ct);

        // (f) open-exception ageing.
        var openExceptions = await db.CommissionExceptions
            .IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.Status == "Open", ct);
        var openOver24h = await db.CommissionExceptions
            .IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.Status == "Open" && x.FirstSeenAtUtc <= dayAgo, ct);
        var oldestException = await db.CommissionExceptions
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == "Open")
            .Select(x => (DateTime?)x.FirstSeenAtUtc).MinAsync(ct);

        // (g) oldest unstatemented Live accrual + stale generation.
        var oldestAccrual = await db.CommissionAccruals
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => !x.IsShadow && x.StatementId == null)
            .Select(x => (DateTime?)x.CompletedAtUtc).MinAsync(ct);
        var staleTenants = await StaleGenerationTenantsAsync(dayAgo, ct);

        // (h) sweep health: sync-state errors, cursor lag,
        // waiting refund drives, poison/dead-letter visibility.
        // A missing completed-orders cursor while intervals
        // exist means the sweep never completed a pass — that
        // is a sweep failure, not a healthy zero (the missing
        // leg defers everything in that state, so this is the
        // alarm that carries it).
        var errorStates = syncStates
            .Where(x => !string.IsNullOrEmpty(x.LastError)).ToList();
        var sweepFailures = errorStates.Count;
        if (hold is null && missingLeg.HasIntervals) sweepFailures++;
        // Broken cursor (P2-1): a hold/ahead row that exists
        // with a null timestamp names no position — the sweep
        // wrote state it cannot resume from, which is a sweep
        // failure, not a healthy zero. A row already carrying
        // a LastError is counted once above, never twice for
        // the same row (the facts-port-absent leg writes
        // exactly that shape).
        sweepFailures += new[] { hold, ahead }.Count(row =>
            row is not null && row.LastTimestampUtc is null
            && string.IsNullOrEmpty(row.LastError));
        // Cursor lag probes from the usable position of the
        // pair: a broken ahead row does not blind the lag leg
        // while the hold position still stands (and vice
        // versa); with neither usable the lag is unknown
        // (null) and the broken-cursor failure above carries
        // the alarm.
        var cursorLag = await CursorLagHoursAsync(now,
            ahead?.LastTimestampUtc is not null ? ahead : hold, ct);
        var (waitingRefunds, oldestWaiting) = await WaitingRefundsAsync(ct);
        var poisonDrives = await db.CommissionRefundDrives
            .IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.AttemptCount >= 5
                || (x.LastError != null && x.UpdatedAtUtc <= dayAgo), ct);
        var poison = poisonDrives
            + errorStates.Count(x => x.UpdatedAtUtc <= dayAgo);

        // (i) 24h events. Waives from audit; large manual
        // adjustments from the adjustment rows the audit mirrors
        // (amount is a column there, text in the audit; shadow
        // rows excluded — the ManualShape check constraint
        // already forbids shadow manual rows, so the filter is
        // defence against a tampered/dropped constraint, and
        // shadow money is never a live-ledger event); rate
        // decreases parsed from the
        // rate-set audit before/after facts. The audit's
        // "before" is the rate effective at write time (the
        // currently-effective rate, CommissionRateService
        // future-PUT leg), never the scheduled predecessor it
        // replaced — so replacing a scheduled 8% with 6% while
        // 5% is effective is not a decrease, and replacing a
        // scheduled 3% with 4% while 5% is effective is. A
        // clear is counted separately because the inherited
        // rate it falls back to is not in the audit row, so
        // calling every clear a decrease would invent facts.
        // Plan-version rate decreases are deliberately excluded
        // (recorded decision): the plan leg is a column on the
        // plan version, publishing a version with a lower rate
        // is a plan-catalogue act already visible in plan
        // audit, and no commission.*_rate_set audit exists for
        // it — counting it here would double-report catalogue
        // changes as commission events.
        var waives = await db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.Operation == "commission.exception_waived"
                && x.OccurredAtUtc >= dayAgo, ct);
        var largeManual = await db.CommissionAdjustments
            .IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => (x.Kind == CommissionAdjustmentKinds.ManualCredit
                    || x.Kind == CommissionAdjustmentKinds.ManualDebit)
                && !x.IsShadow
                && x.Amount > LargeManualAdjustmentThreshold
                && x.CreatedAtUtc >= dayAgo, ct);
        var rateOperations = new[]
        {
            "commission.platform_rate_set", "commission.platform_rate_cleared",
            "commission.tenant_rate_set", "commission.tenant_rate_cleared",
            "commission.branch_rate_set", "commission.branch_rate_cleared",
        };
        var rateAudits = await db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.OccurredAtUtc >= dayAgo
                && rateOperations.Contains(x.Operation))
            .Select(x => new { x.Operation, x.Reason })
            .ToListAsync(ct);
        var rateDecreases = rateAudits.Count(x =>
            x.Operation.EndsWith("_rate_set", StringComparison.Ordinal)
            && IsRateDecrease(x.Reason));
        var rateClears = rateAudits.Count(x =>
            x.Operation.EndsWith("_rate_cleared", StringComparison.Ordinal));

        var result = new CommissionReconciliationResult(
            now, missingLeg.Missing, missingLeg.Deferred,
            missingLeg.AgedDeferred, missingLeg.Truncated,
            missingLeg.Unknown, coexistence, footing,
            statementsChecked, negativeCreditTenants, rateOverlaps,
            multipleOpenScopes,
            (missingLeg.Missing ?? 0) + missingLeg.AgedDeferred
                + coexistence + footing
                + negativeCreditTenants + rateOverlaps,
            openExceptions, openOver24h,
            AgeHours(now, oldestException),
            AgeHours(now, oldestAccrual),
            staleTenants, sweepFailures,
            errorStates.Count == 0
                ? null
                : errorStates.Max(x => (now - x.UpdatedAtUtc).TotalHours),
            cursorLag,
            waitingRefunds, AgeHours(now, oldestWaiting), poison,
            rateDecreases, rateClears, waives, largeManual);
        snapshot?.Publish(result);
        return result;
    }

    /// <summary>Cursor lag is only an alarm when unprocessed
    /// completions actually exist: a quiet platform's healthy
    /// sweep leaves the cursor at the last completion however
    /// old that is, and ageing that position would alarm
    /// forever on no work. Proven by probing the facts stream
    /// for one history row after the processed-through
    /// position older than the sweep grace; lag is then the
    /// cursor position's age. Without a facts port or cursor
    /// the leg is unknown (null), never a fabricated zero; the
    /// refunds stream has no facts leg here — waiting refunds
    /// surface on their own count/age.</summary>
    private sealed record SyncRow(string Stream,
        DateTime? LastTimestampUtc, Guid? LastId,
        DateTime UpdatedAtUtc, string? LastError);

    /// <summary>One sweep cursor position: (timestamp, order
    /// id) keyset. Id null on a legacy row that never recorded
    /// one — exact-timestamp boundary candidates then defer
    /// instead of alarming on timestamp alone (P2-1). A row
    /// with a null timestamp has no position at all (broken
    /// cursor, counted as a sweep failure in ScanAsync).</summary>
    private sealed record CursorPosition(DateTime TimestampUtc, Guid? OrderId);

    private static CursorPosition? PositionOf(SyncRow? row)
        => row?.LastTimestampUtc is { } ts
            ? new CursorPosition(ts, row.LastId)
            : null;

    private async Task<double?> CursorLagHoursAsync(
        DateTime now, SyncRow? throughState, CancellationToken ct)
    {
        if (facts is null || throughState?.LastTimestampUtc is not DateTime through)
            return null;
        // Probe strictly after the cursor position: keyset
        // after (timestamp, id) when the id is recorded, so a
        // same-timestamp row behind the cursor still proves
        // lag; a legacy id-less cursor probes past its
        // timestamp (boundary rows are unprovable either way).
        var probe = throughState.LastId is { } throughId
            ? await facts.ListCompletedAsync(through, through, throughId, 1, ct)
            : await facts.ListCompletedAsync(
                through.AddTicks(1), null, null, 1, ct);
        return probe.HistoryCount > 0
                && probe.LastCompletedAtUtc is { } next
                && next <= now - SweepGrace
            ? (now - through).TotalHours
            : null;
    }

    /// <summary>Waiting-refund summary for the worker cycle log
    /// (BILL-11 scope 3): durable refund-drive markers are the
    /// waiting set — orders whose refund drive has not reached a
    /// decided outcome (waiting on exception/accrual, flag-off
    /// deferred, or poison-retrying). Cheap count + oldest.</summary>
    public async Task<(int Count, double? OldestAgeHours)>
        WaitingRefundSummaryAsync(CancellationToken ct = default)
    {
        var (count, oldest) = await WaitingRefundsAsync(ct);
        return (count, AgeHours(UtcNow, oldest));
    }

    private async Task<(int Count, DateTime? Oldest)> WaitingRefundsAsync(
        CancellationToken ct)
    {
        var count = await db.CommissionRefundDrives
            .IgnoreQueryFilters().AsNoTracking().CountAsync(ct);
        var oldest = count == 0
            ? null
            : await db.CommissionRefundDrives
                .IgnoreQueryFilters().AsNoTracking()
                .Select(x => (DateTime?)x.CreatedAtUtc).MinAsync(ct);
        return (count, oldest);
    }

    private static double? AgeHours(DateTime now, DateTime? oldest)
        => oldest is { } at ? Math.Max(0, (now - at).TotalHours) : null;

    private static readonly Regex RateSetFacts = new(
        @"^before ([0-9]+(?:\.[0-9]+)?)%, after ([0-9]+(?:\.[0-9]+)?)%",
        RegexOptions.Compiled);

    private static bool IsRateDecrease(string? reason)
    {
        // Malformed audit text (tamper, format drift, absurd
        // magnitudes) is not a decrease and never crashes the
        // scan — TryParse, not Parse.
        if (reason is null) return false;
        var match = RateSetFacts.Match(reason);
        return match.Success
            && decimal.TryParse(match.Groups[1].Value,
                NumberStyles.Number, CultureInfo.InvariantCulture, out var before)
            && decimal.TryParse(match.Groups[2].Value,
                NumberStyles.Number, CultureInfo.InvariantCulture, out var after)
            && after < before;
    }

    private sealed record IntervalRow(Guid TenantId, DateTime FromUtc,
        DateTime? ToUtc);

    private sealed record MissingLeg(
        int? Missing, int Deferred, int AgedDeferred,
        bool Truncated, bool Unknown, bool HasIntervals);

    // (a) completed-in-interval with neither accrual nor exception.
    private async Task<MissingLeg> MissingOrdersAsync(
        DateTime now, CursorPosition? hold, CursorPosition? through,
        CancellationToken ct)
    {
        var windowFloor = now - MissingWindow;
        // Deferred ageing: extend the window back to the hold
        // cursor so flag-off completions cannot age out of the
        // 35-day window unseen; capped, and hitting the cap
        // truncates honestly.
        var extendedFloor = windowFloor;
        var truncated = false;
        if (hold is { } holdPos && holdPos.TimestampUtc < windowFloor)
        {
            extendedFloor = holdPos.TimestampUtc > now - DeferredWindowCap
                ? holdPos.TimestampUtc
                : now - DeferredWindowCap;
            if (holdPos.TimestampUtc < extendedFloor) truncated = true;
        }
        var intervals = await db.CommissionEnablements
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.FromUtc < now
                && (x.ToUtc == null || x.ToUtc > extendedFloor))
            .Select(x => new IntervalRow(x.TenantId, x.FromUtc, x.ToUtc))
            .ToListAsync(ct);
        if (facts is null)
            return new MissingLeg(null, 0, 0, false, true,
                intervals.Count > 0);
        if (intervals.Count == 0)
            return new MissingLeg(0, 0, 0, false, false, false);
        var end = now - SweepGrace;
        var byTenant = intervals
            .GroupBy(x => x.TenantId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var perTenantBudget = Math.Clamp(
            TotalHistoryBudget / byTenant.Count,
            MinPerTenantBudget, MaxPerTenantBudget);
        var remainingTotal = TotalHistoryBudget;
        var missing = 0;
        var deferred = 0;
        var agedDeferred = 0;
        var unknown = false;

        // Flag state observed for every interval tenant each
        // scan (P2-1): the recheck grace anchors at the first
        // scan observation of the flag on, so the stamp must
        // track re-enable even for tenants the paging budget
        // does not reach or whose candidates are all covered.
        // Evaluation is snapshot-cached in the flag service;
        // this is a daily scan, not a hot path.
        var flagByTenant = new Dictionary<Guid, bool>();
        var flagOnObserved = new Dictionary<Guid, DateTime>();
        foreach (var tenantId in byTenant.Keys)
        {
            var flagOn = await FlagOnAsync(tenantId, ct);
            flagByTenant[tenantId] = flagOn;
            if (snapshot is null) continue;
            if (flagOn)
                flagOnObserved[tenantId] =
                    snapshot.ObserveFlagOn(tenantId, now);
            else
                snapshot.ObserveFlagOff(tenantId);
        }

        foreach (var tenantId in TenantVisitOrder(byTenant.Keys, now))
        {
            if (remainingTotal < MinPerTenantBudget)
            {
                // Tenants left unscanned: the count is a lower
                // bound and the leg is unknown for them.
                truncated = true;
                unknown = true;
                break;
            }
            var tenantIntervals = byTenant[tenantId];
            var tenantStart = tenantIntervals.Min(x => x.FromUtc);
            if (tenantStart < extendedFloor) tenantStart = extendedFloor;
            if (end <= tenantStart) continue;
            var budget = Math.Min(perTenantBudget, remainingTotal);
            var seen = new HashSet<Guid>();
            var recentStart = now - RecentSlice;
            if (recentStart < tenantStart) recentStart = tenantStart;
            // Recent slice first with half the budget; the
            // remainder pages the disjoint window slice
            // [tenantStart, recentStart) — never the recent
            // range again, so duplicates cannot consume budget
            // (P2-2) — and whatever the window slice does not
            // spend rolls back into a recent-slice extension
            // continuing its keyset.
            var recentBudget = (budget + 1) / 2;
            var recent = await ScanSliceAsync(
                tenantId, tenantIntervals, recentStart, end.AddTicks(1),
                recentBudget, seen, classify, ct);
            var windowBudget = budget - recent.Examined;
            var window = windowBudget > 0 && recentStart > tenantStart
                ? await ScanSliceAsync(
                    tenantId, tenantIntervals, tenantStart, recentStart,
                    windowBudget, seen, classify, ct)
                : new SliceResult(0, false, null, null);
            var leftover = budget - recent.Examined - window.Examined;
            var extension = new SliceResult(0, recent.Truncated, null, null);
            if (recent.Truncated && leftover > 0)
                extension = await ScanSliceAsync(
                    tenantId, tenantIntervals, recentStart, end.AddTicks(1),
                    leftover, seen, classify, ct,
                    recent.AfterAt, recent.AfterId);
            remainingTotal -= recent.Examined + window.Examined
                + extension.Examined;
            truncated |= window.Truncated || extension.Truncated;
            continue;

            async Task classify(IReadOnlyList<CommissionOrderFacts> candidates)
            {
                var orderIds = candidates.Select(r => r.OrderId).ToList();
                var accrued = (await db.CommissionAccruals
                        .IgnoreQueryFilters().AsNoTracking()
                        .Where(x => orderIds.Contains(x.OrderId))
                        .Select(x => x.OrderId).ToListAsync(ct))
                    .ToHashSet();
                var excepted = (await db.CommissionExceptions
                        .IgnoreQueryFilters().AsNoTracking()
                        .Where(x => orderIds.Contains(x.OrderId))
                        .Select(x => x.OrderId).ToListAsync(ct))
                    .ToHashSet();
                foreach (var row in candidates)
                {
                    if (accrued.Contains(row.OrderId)
                        || excepted.Contains(row.OrderId))
                        continue;
                    var completed = row.CompletedAtUtc!.Value;
                    var isMissing = false;
                    if (flagByTenant[tenantId])
                    {
                        switch (ZoneOf(completed, row.OrderId, hold, through))
                        {
                            case CursorZone.Decided:
                                // Sweep examined and decided it;
                                // no accrual/exception is loss.
                                isMissing = true;
                                break;
                            case CursorZone.Recheck:
                                // Examinable-age grace (P2-1):
                                // 24h from max(completion, flag
                                // first observed on) — a
                                // re-enable backlog defers
                                // however old it is. Without a
                                // snapshot there is no
                                // observation stamp and the
                                // anchor is completion alone.
                                var examinable = completed;
                                if (flagOnObserved.TryGetValue(
                                        tenantId, out var observed)
                                    && observed > examinable)
                                    examinable = observed;
                                isMissing = now >= examinable + RecheckGrace;
                                break;
                            case CursorZone.LegacyBoundary:
                                // Id-less scan-ahead boundary
                                // (O2): unprovable either way, so
                                // deferred however old the flag
                                // observation — the aged-deferred
                                // leg below is the bound that
                                // alarms it past 35d if the
                                // cursor never gains a LastId.
                                break;
                            case CursorZone.Unexamined:
                                break;
                        }
                    }
                    if (isMissing) missing++;
                    else
                    {
                        deferred++;
                        if (completed < windowFloor) agedDeferred++;
                    }
                }
            }
        }
        return new MissingLeg(missing, deferred, agedDeferred,
            truncated, unknown, true);
    }

    private enum CursorZone { Decided, Recheck, LegacyBoundary, Unexamined }

    /// <summary>Where a candidate sits against the sweep
    /// cursors, compared as (timestamp, order id) keyset
    /// positions — same-instant ordering is the database's
    /// uuid order ("N" ordinal), matching the processor's
    /// cursor discipline. Decided: at or before the hold
    /// position (examined and decided — an id-proven hold
    /// position decides even a legacy-boundary candidate).
    /// Unexamined: after the scan-ahead position, or no
    /// scan-ahead position exists. LegacyBoundary (BILL-11
    /// O2): exactly at an id-less legacy scan-ahead timestamp
    /// — the sweep may or may not have examined this row, and
    /// timestamp alone proves neither, so it defers (bounded
    /// by the aged-deferred leg) until the cursor is
    /// rewritten with LastId; it never enters the recheck
    /// grace, whose expiry would alarm it missing on exactly
    /// that unproven timestamp. Recheck: strictly between
    /// hold and scan-ahead (including an exact hold-timestamp
    /// candidate an id-less hold cannot prove decided — the
    /// scan-ahead position past it proves examination, so the
    /// examinable grace governs).</summary>
    private static CursorZone ZoneOf(DateTime completedUtc, Guid orderId,
        CursorPosition? hold, CursorPosition? through)
    {
        if (through is null) return CursorZone.Unexamined;
        if (completedUtc > through.TimestampUtc) return CursorZone.Unexamined;
        if (completedUtc == through.TimestampUtc
            && through.OrderId is { } throughId
            && string.CompareOrdinal(
                orderId.ToString("N"), throughId.ToString("N")) > 0)
            return CursorZone.Unexamined;
        if (hold is not null
            && (completedUtc < hold.TimestampUtc
                || (completedUtc == hold.TimestampUtc
                    && hold.OrderId is { } holdId
                    && string.CompareOrdinal(
                        orderId.ToString("N"), holdId.ToString("N")) <= 0)))
            return CursorZone.Decided;
        if (completedUtc == through.TimestampUtc
            && through.OrderId is null)
            return CursorZone.LegacyBoundary;
        return CursorZone.Recheck;
    }

    private sealed record SliceResult(int Examined, bool Truncated,
        DateTime? AfterAt, Guid? AfterId);

    /// <summary>One tenant slice [sliceStart, endExclusive)
    /// oldest-first through the per-tenant facts leg, at most
    /// <paramref name="budget"/> history rows, optionally
    /// continuing a keyset position (the recent-slice
    /// extension). Candidates are in-interval completions not
    /// already seen in an earlier slice. Truncated is exact:
    /// budget exhaustion probes one further history row (not
    /// classified) to prove more exists instead of
    /// guessing.</summary>
    private async Task<SliceResult> ScanSliceAsync(
        Guid tenantId,
        IReadOnlyList<IntervalRow> tenantIntervals,
        DateTime sliceStart, DateTime endExclusive, int budget,
        HashSet<Guid> seen,
        Func<IReadOnlyList<CommissionOrderFacts>, Task> classify,
        CancellationToken ct,
        DateTime? afterAt = null, Guid? afterId = null)
    {
        var examined = 0;
        while (examined < budget)
        {
            var take = Math.Min(FactsPageSize, budget - examined);
            var page = await facts!.ListCompletedForTenantAsync(
                tenantId, sliceStart, endExclusive, afterAt, afterId,
                take, ct);
            examined += page.HistoryCount;
            var candidates = page.Rows
                .Where(r => r.CompletedAtUtc is { } completed
                    && completed >= sliceStart && completed < endExclusive
                    && seen.Add(r.OrderId)
                    && tenantIntervals.Any(i => completed >= i.FromUtc
                        && (i.ToUtc == null || completed < i.ToUtc)))
                .ToList();
            if (candidates.Count > 0) await classify(candidates);
            if (page.LastCompletedAtUtc is { } lastAt)
            {
                afterAt = lastAt;
                afterId = page.LastOrderId;
            }
            if (page.HistoryCount < take
                || page.LastCompletedAtUtc is null
                || page.LastCompletedAtUtc >= endExclusive)
                return new SliceResult(examined, false, afterAt, afterId);
        }
        // Budget exhausted on a full page: probe one row to
        // prove truncation instead of assuming it.
        var probe = await facts!.ListCompletedForTenantAsync(
            tenantId, sliceStart, endExclusive, afterAt, afterId, 1, ct);
        return new SliceResult(examined,
            probe.HistoryCount > 0
                && probe.LastCompletedAtUtc is { } next
                && next < endExclusive,
            afterAt, afterId);
    }

    /// <summary>Tenant visit order (P2-3): stable FNV-1a hash
    /// order, rotated daily by the number of tenants the total
    /// budget can floor-fund (50,000 / 200 = 250 places) once
    /// the tenant count exceeds that — the visited window
    /// advances a full window a day instead of re-rolling a
    /// date-seeded hash whose unscanned tail mostly repeated.
    /// Guarantee and assumptions are in the class bounds
    /// doc.</summary>
    private static List<Guid> TenantVisitOrder(
        IEnumerable<Guid> tenantIds, DateTime now)
    {
        var ordered = tenantIds.OrderBy(RotationKey).ToList();
        var fundedPerDay = TotalHistoryBudget / MinPerTenantBudget;
        if (ordered.Count <= fundedPerDay) return ordered;
        var dayNumber = (now.Date - DateTime.UnixEpoch).Days;
        var offset = (int)((long)dayNumber * fundedPerDay % ordered.Count);
        return ordered.Skip(offset).Concat(ordered.Take(offset)).ToList();
    }

    private static uint RotationKey(Guid tenantId)
    {
        // FNV-1a over the tenant id: a stable visit order the
        // daily rotation above slides a window across.
        var hash = 2166136261u;
        foreach (var b in tenantId.ToByteArray())
            hash = (hash ^ b) * 16777619u;
        return hash;
    }

    private async Task<bool> FlagOnAsync(Guid tenantId, CancellationToken ct)
    {
        // Mirrors CommissionAccrualCore.FlagOnAsync fail-closed:
        // absent evaluator or evaluator failure means off, so
        // unprocessed completions read as deferred, not missing.
        if (flags is null || tenantId == Guid.Empty) return false;
        try
        {
            return await flags.IsEnabledAsync(
                KnownFeatureFlags.SubscriptionCommission, tenantId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    // (c) statement footing: claimed sums vs stored totals on the
    // latest statements, plus orphan / cross-tenant / shadow
    // claims globally. Statemented+unstatemented = total accruals
    // reduces to these legs: every accrual is statemented xor
    // unstatemented by its StatementId, so the identity can only
    // break through a claim pointing at a missing/other-tenant
    // statement or a statement whose stored totals do not foot
    // to its claimed set — exactly what is counted here.
    // Claimed sums aggregate server-side on PostgreSQL
    // (GroupBy StatementId[/Kind]); the SQLite fallback groups
    // the same projection in memory.
    private async Task<(int Issues, int StatementsChecked)> FootingAsync(
        CancellationToken ct)
    {
        var statements = await db.CommissionStatements
            .IgnoreQueryFilters().AsNoTracking()
            .OrderByDescending(x => x.IssuedAtUtc)
            .ThenByDescending(x => x.Id)
            .Take(MaxStatementsChecked)
            .Select(x => new
            {
                x.Id, x.TenantId, x.GrossCommission, x.ReversalTotal,
                x.ManualAdjustmentNet, x.PreCreditNetAmount,
                x.AccrualCount, x.AdjustmentCount,
            })
            .ToListAsync(ct);
        var issues = 0;
        if (statements.Count > 0)
        {
            var ids = statements.Select(x => x.Id).ToList();
            var accrualAgg = new Dictionary<Guid, (decimal Gross, int Count)>();
            var adjustmentAgg = new Dictionary<Guid,
                (decimal Reversals, decimal ManualNet, int Count)>();
            foreach (var chunk in ids.Chunk(250))
            {
                var chunkIds = chunk.ToList();
                if (ServerSide)
                {
                    foreach (var row in await db.CommissionAccruals
                                 .IgnoreQueryFilters().AsNoTracking()
                                 .Where(x => x.StatementId != null
                                     && chunkIds.Contains(x.StatementId.Value))
                                 .GroupBy(x => x.StatementId!.Value)
                                 .Select(g => new
                                 {
                                     StatementId = g.Key,
                                     Gross = g.Sum(x => x.CommissionAmount),
                                     Count = g.Count(),
                                 }).ToListAsync(ct))
                        accrualAgg[row.StatementId] = (row.Gross, row.Count);
                    foreach (var row in await db.CommissionAdjustments
                                 .IgnoreQueryFilters().AsNoTracking()
                                 .Where(x => x.StatementId != null
                                     && chunkIds.Contains(x.StatementId.Value))
                                 .GroupBy(x => new { StatementId = x.StatementId!.Value, x.Kind })
                                 .Select(g => new
                                 {
                                     g.Key.StatementId,
                                     g.Key.Kind,
                                     Total = g.Sum(x => x.Amount),
                                     Count = g.Count(),
                                 }).ToListAsync(ct))
                    {
                        var current = adjustmentAgg.GetValueOrDefault(row.StatementId);
                        adjustmentAgg[row.StatementId] = (
                            current.Reversals + (row.Kind
                                == CommissionAdjustmentKinds.RefundReversal
                                ? row.Total : 0m),
                            current.ManualNet + row.Kind switch
                            {
                                CommissionAdjustmentKinds.ManualDebit => row.Total,
                                CommissionAdjustmentKinds.ManualCredit => -row.Total,
                                _ => 0m,
                            },
                            current.Count + row.Count);
                    }
                }
                else
                {
                    foreach (var group in (await db.CommissionAccruals
                                 .IgnoreQueryFilters().AsNoTracking()
                                 .Where(x => x.StatementId != null
                                     && chunkIds.Contains(x.StatementId.Value))
                                 .Select(x => new { x.StatementId, x.CommissionAmount })
                                 .ToListAsync(ct))
                             .GroupBy(x => x.StatementId!.Value))
                        accrualAgg[group.Key] = (
                            group.Sum(x => x.CommissionAmount), group.Count());
                    foreach (var group in (await db.CommissionAdjustments
                                 .IgnoreQueryFilters().AsNoTracking()
                                 .Where(x => x.StatementId != null
                                     && chunkIds.Contains(x.StatementId.Value))
                                 .Select(x => new { x.StatementId, x.Kind, x.Amount })
                                 .ToListAsync(ct))
                             .GroupBy(x => x.StatementId!.Value))
                        adjustmentAgg[group.Key] = (
                            group.Where(x => x.Kind
                                    == CommissionAdjustmentKinds.RefundReversal)
                                .Sum(x => x.Amount),
                            group.Where(x => x.Kind
                                    == CommissionAdjustmentKinds.ManualDebit)
                                .Sum(x => x.Amount)
                                - group.Where(x => x.Kind
                                    == CommissionAdjustmentKinds.ManualCredit)
                                    .Sum(x => x.Amount),
                            group.Count());
                }
            }
            foreach (var statement in statements)
            {
                var (gross, accrualCount) =
                    accrualAgg.GetValueOrDefault(statement.Id);
                var (reversals, manualNet, adjustmentCount) =
                    adjustmentAgg.GetValueOrDefault(statement.Id);
                if (gross != statement.GrossCommission
                    || reversals != statement.ReversalTotal
                    || manualNet != statement.ManualAdjustmentNet
                    || statement.PreCreditNetAmount
                        != statement.GrossCommission - statement.ReversalTotal
                            + statement.ManualAdjustmentNet
                    || accrualCount != statement.AccrualCount
                    || adjustmentCount != statement.AdjustmentCount)
                    issues++;
            }
        }
        issues += await db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.StatementId != null
                && !db.CommissionStatements.IgnoreQueryFilters()
                    .Any(s => s.Id == x.StatementId), ct);
        issues += await db.CommissionAdjustments.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.StatementId != null
                && !db.CommissionStatements.IgnoreQueryFilters()
                    .Any(s => s.Id == x.StatementId), ct);
        issues += await db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.StatementId != null
                && db.CommissionStatements.IgnoreQueryFilters()
                    .Any(s => s.Id == x.StatementId && s.TenantId != x.TenantId), ct);
        issues += await db.CommissionAdjustments.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.StatementId != null
                && db.CommissionStatements.IgnoreQueryFilters()
                    .Any(s => s.Id == x.StatementId && s.TenantId != x.TenantId), ct);
        issues += await db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.IsShadow && x.StatementId != null, ct);
        issues += await db.CommissionAdjustments.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.IsShadow && x.StatementId != null, ct);
        return (issues, statements.Count);
    }

    // (d) credit balances ≥ 0: commission credit earned vs applied
    // (per tenant and per earn row), cross-tenant applications
    // (application TenantId ≠ earn TenantId — one tenant's
    // credit spent on another's bill is an integrity break
    // however the sums foot), overpayment credit per source
    // payment by the ledger formula (the balance read clamps per
    // source at zero, which would hide a negative — the scan
    // counts the unclamped truth). Aggregates run server-side
    // on PostgreSQL; SQLite groups the same projections in
    // memory.
    private async Task<int> NegativeCreditTenantsAsync(CancellationToken ct)
    {
        var negative = new HashSet<Guid>();
        if (ServerSide)
        {
            var earnedByTenant = await db.CommissionCredits
                .IgnoreQueryFilters().AsNoTracking()
                .GroupBy(x => x.TenantId)
                .Select(g => new { TenantId = g.Key, Total = g.Sum(x => x.Amount) })
                .ToDictionaryAsync(x => x.TenantId, x => x.Total, ct);
            foreach (var row in await db.CommissionCreditApplications
                         .IgnoreQueryFilters().AsNoTracking()
                         .GroupBy(x => x.TenantId)
                         .Select(g => new
                         {
                             TenantId = g.Key,
                             Total = g.Sum(x => x.Amount),
                         }).ToListAsync(ct))
                if (row.Total > earnedByTenant.GetValueOrDefault(row.TenantId))
                    negative.Add(row.TenantId);
            // Per-earn over-application, orphan applications and
            // cross-tenant applications: only violating tenants
            // cross the wire.
            foreach (var tenantId in await (
                         from a in db.CommissionCreditApplications
                             .IgnoreQueryFilters().AsNoTracking()
                         join c in db.CommissionCredits
                             .IgnoreQueryFilters().AsNoTracking()
                             on a.CreditId equals c.Id
                         group a by new { a.CreditId, c.TenantId, c.Amount } into g
                         where g.Sum(x => x.Amount) > g.Key.Amount
                         select g.Key.TenantId).ToListAsync(ct))
                negative.Add(tenantId);
            foreach (var tenantId in await db.CommissionCreditApplications
                         .IgnoreQueryFilters().AsNoTracking()
                         .Where(a => !db.CommissionCredits
                             .IgnoreQueryFilters().Any(c => c.Id == a.CreditId))
                         .Select(a => a.TenantId).Distinct().ToListAsync(ct))
                negative.Add(tenantId);
            foreach (var tenantId in await (
                         from a in db.CommissionCreditApplications
                             .IgnoreQueryFilters().AsNoTracking()
                         join c in db.CommissionCredits
                             .IgnoreQueryFilters().AsNoTracking()
                             on a.CreditId equals c.Id
                         where a.TenantId != c.TenantId
                         select a.TenantId).Distinct().ToListAsync(ct))
                negative.Add(tenantId);
        }
        else
        {
            var earns = await db.CommissionCredits
                .IgnoreQueryFilters().AsNoTracking()
                .Select(x => new { x.Id, x.TenantId, x.Amount }).ToListAsync(ct);
            var applications = await db.CommissionCreditApplications
                .IgnoreQueryFilters().AsNoTracking()
                .Select(x => new { x.TenantId, x.CreditId, x.Amount })
                .ToListAsync(ct);
            var earnedByTenant = earns.GroupBy(x => x.TenantId)
                .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));
            foreach (var group in applications.GroupBy(x => x.TenantId))
                if (group.Sum(x => x.Amount)
                    > earnedByTenant.GetValueOrDefault(group.Key))
                    negative.Add(group.Key);
            var earnById = earns.ToDictionary(x => x.Id, x => x);
            foreach (var group in applications.GroupBy(x => x.CreditId))
                if (!earnById.TryGetValue(group.Key, out var earn)
                    || group.Sum(x => x.Amount) > earn.Amount)
                    negative.Add(group.First().TenantId);
            foreach (var application in applications)
                if (earnById.TryGetValue(application.CreditId, out var earn)
                    && application.TenantId != earn.TenantId)
                    negative.Add(application.TenantId);
        }

        var kinds = new[]
        {
            MoneyCorrectionKind.OverpaymentCredit, MoneyCorrectionKind.CreditApplied,
            MoneyCorrectionKind.CreditRefunded, MoneyCorrectionKind.CreditReversed,
            MoneyCorrectionKind.CreditRestored,
        };
        if (ServerSide)
        {
            // Per-source remaining < 0, HAVING in the database.
            foreach (var tenantId in await db.MoneyCorrections
                         .IgnoreQueryFilters().AsNoTracking()
                         .Where(x => kinds.Contains(x.Kind))
                         .GroupBy(x => new { x.TenantId, x.Currency, x.PaymentId })
                         .Where(g =>
                             g.Sum(x => x.Kind == MoneyCorrectionKind.OverpaymentCredit
                                 || x.Kind == MoneyCorrectionKind.CreditRestored
                                 ? x.Amount : 0m)
                             - g.Sum(x => x.Kind == MoneyCorrectionKind.CreditApplied
                                 || x.Kind == MoneyCorrectionKind.CreditRefunded
                                 || x.Kind == MoneyCorrectionKind.CreditReversed
                                 ? x.Amount : 0m) < 0m)
                         .Select(g => g.Key.TenantId)
                         .Distinct().ToListAsync(ct))
                negative.Add(tenantId);
        }
        else
        {
            var corrections = await db.MoneyCorrections
                .IgnoreQueryFilters().AsNoTracking()
                .Where(x => kinds.Contains(x.Kind))
                .Select(x => new { x.TenantId, x.PaymentId, x.Kind, x.Amount, x.Currency })
                .ToListAsync(ct);
            foreach (var group in corrections.GroupBy(
                         x => (x.TenantId, x.Currency, x.PaymentId)))
            {
                var remaining = group.Sum(x => x.Kind switch
                {
                    MoneyCorrectionKind.OverpaymentCredit => x.Amount,
                    MoneyCorrectionKind.CreditRestored => x.Amount,
                    MoneyCorrectionKind.CreditApplied => -x.Amount,
                    MoneyCorrectionKind.CreditRefunded => -x.Amount,
                    MoneyCorrectionKind.CreditReversed => -x.Amount,
                    _ => 0m,
                });
                if (remaining < 0) negative.Add(group.Key.TenantId);
            }
        }
        return negative.Count;
    }

    // (e) rate overlap per scope: a non-cancelled row starting
    // before its predecessor ends (open predecessor = infinity,
    // so multiple open rows count here too and are also named
    // separately). Service writes prevent this; the scan alarms
    // on direct-insert/tamper shapes.
    private async Task<(int Overlaps, int MultipleOpenScopes)> RateOverlapsAsync(
        CancellationToken ct)
    {
        var rates = await db.CommissionRates
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.CancelledAtUtc == null)
            .Select(x => new
            {
                x.Scope, x.TenantId, x.BranchId,
                x.EffectiveFromUtc, x.EffectiveToUtc,
            })
            .ToListAsync(ct);
        var overlaps = 0;
        var multipleOpen = 0;
        foreach (var scope in rates.GroupBy(
                     x => (x.Scope, x.TenantId, x.BranchId)))
        {
            var rows = scope.OrderBy(x => x.EffectiveFromUtc).ToList();
            if (rows.Count(x => x.EffectiveToUtc == null) > 1)
                multipleOpen++;
            var maxTo = DateTime.MinValue;
            foreach (var row in rows)
            {
                if (row.EffectiveFromUtc < maxTo) overlaps++;
                var to = row.EffectiveToUtc ?? DateTime.MaxValue;
                if (to > maxTo) maxTo = to;
            }
        }
        return (overlaps, multipleOpen);
    }

    // (g) stale generation: pending finals whose interval closed
    // over 24h ago (same derivation as the queue count), plus
    // open-Live tenants whose next canonical boundary from the
    // stored watermark/pattern fell due over 24h ago. The
    // no-watermark leg derives the first slice exactly as
    // generation does (BILL-11 alarm-accuracy P2-4): the shared
    // DeriveCanonicalSlice from the interval From — generating
    // episode at From anchors the pattern at that episode's
    // start, so enabling 20d into an episode makes the first
    // slice due at From+10d (episode start + 30d), truncated
    // by a successor episode or cycle switch as the generator
    // truncates — never From+30d, which alarmed up to ~29d
    // late. Enable-before-episode (BILL-10 P1-2) is unchanged:
    // no generating episode at From advances the start to the
    // first episode start, and a still-future episode derives
    // a future slice end — the honest pending_episode none,
    // not stale. Open Live with no episode ever (none started,
    // none scheduled): the enablement precondition should
    // prevent it, but if reachable it flags stale 30d after
    // From — a Live interval that can never generate must not
    // read healthy forever, and 30d is the first-slice length
    // every other leg uses.
    private async Task<int> StaleGenerationTenantsAsync(
        DateTime dayAgo, CancellationToken ct)
    {
        var stale = (await CommissionStatementCore
                .PendingFinalIntervals(db, dayAgo)
                .Select(x => x.TenantId).Distinct().ToListAsync(ct))
            .ToHashSet();
        var openLive = await db.CommissionEnablements
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Mode == CommissionEnablementModes.Live && x.ToUtc == null)
            .Select(x => new { x.TenantId, x.FromUtc }).ToListAsync(ct);
        if (openLive.Count == 0) return stale.Count;
        var tenantIds = openLive.Select(x => x.TenantId).Distinct().ToList();
        var states = (await db.CommissionTenantStates
                .IgnoreQueryFilters().AsNoTracking()
                .Where(x => tenantIds.Contains(x.TenantId))
                .Select(x => new
                {
                    x.TenantId, x.LastStatementPeriodEndUtc,
                    x.SlicePatternAnchorUtc, x.SlicePatternCycle,
                })
                .ToListAsync(ct))
            .ToDictionary(x => x.TenantId);
        var episodesByTenant = (await db.Subscriptions
                .IgnoreQueryFilters().AsNoTracking()
                .Where(x => tenantIds.Contains(x.TenantId))
                .ToListAsync(ct))
            .GroupBy(x => x.TenantId)
            .ToDictionary(g => g.Key, g => g.ToList());
        foreach (var interval in openLive)
        {
            if (stale.Contains(interval.TenantId)) continue;
            states.TryGetValue(interval.TenantId, out var state);
            if (state?.LastStatementPeriodEndUtc is { } watermark)
            {
                var nextBoundary = CommissionStatementCore.NextBoundary(
                    state.SlicePatternAnchorUtc ?? watermark,
                    state.SlicePatternCycle ?? nameof(BillingCycle.Monthly),
                    watermark);
                if (nextBoundary <= dayAgo) stale.Add(interval.TenantId);
                continue;
            }
            var episodes = episodesByTenant.GetValueOrDefault(interval.TenantId)
                ?? new List<TenantSubscription>();
            var start = interval.FromUtc;
            if (CommissionStatementCore.GeneratingEpisode(episodes, start)
                    is null)
            {
                var firstStart = CommissionStatementCore
                    .FirstEpisodeStartAfter(episodes, start);
                if (firstStart is not { } episodeStart)
                {
                    // No episode ever: stale 30d after From
                    // (rule in the leg comment above).
                    if (interval.FromUtc.AddDays(30) <= dayAgo)
                        stale.Add(interval.TenantId);
                    continue;
                }
                start = episodeStart;
            }
            var slice = CommissionStatementCore.DeriveCanonicalSlice(
                episodes, state?.SlicePatternAnchorUtc,
                state?.SlicePatternCycle, start);
            if (slice is not null && slice.PeriodEndUtc <= dayAgo)
                stale.Add(interval.TenantId);
        }
        return stale.Count;
    }

}
