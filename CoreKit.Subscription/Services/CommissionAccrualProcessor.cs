using CoreKit.FeatureFlags.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Trusted commission accrual processor (BILL-04): the completion
/// hook entry point and the reconciliation sweep that runs inside
/// SubscriptionLifecycleWorker (no new worker, BILL-02 §4.1). The
/// completion history row is the durable pending record; the hook
/// is latency, the sweep is correctness, unique constraints are
/// exactly-once. No permission check — callers are the Integration
/// hook adapter (post-commit, non-fatal to the order) and the
/// lifecycle worker, both in RLS system scope.
///
/// Sweep discipline (BILL-04 fix cycle — three separate cursors in
/// SUB_CommissionSyncStates, never one conflated position):
/// 1. PROGRESS cursor ("completed-orders"): forward-only keyset
///    (CompletedAtUtc, OrderId) scan from the persisted position
///    (initially the first enablement instant), pages of 200, at
///    most 10 pages per pass. It never resets into the lookback
///    window and never regresses, so more than a pass-cap of rows
///    in the window still reaches the newest rows over successive
///    passes (HasBacklog keeps the worker looping while it
///    advances). The cursor holds before the first flag-deferred
///    order — in-pass paging continues past it so other tenants
///    are not starved — so a kill-switch pause longer than the
///    lookback still catch-up accrues on release.
/// 2. LOOKBACK cursor ("completed-orders-lookback"): the mandatory
///    trailing-7-day re-scan for late-committing history rows,
///    walked in bounded slices (5 pages per pass, skipped while
///    progress has backlog) and restarted at the then-current
///    window start when a cycle completes. A deferred row holds
///    this cursor too, preserving its position past the 7-day
///    horizon until release. Already-processed rows are bulk
///    pre-filtered (accrual / closed-or-open exception / outside
///    every interval) without per-order processing, and never
///    count as new work — an idle window cannot livelock the
///    worker into immediate or 1-minute rescans.
/// 3. EXCEPTION-RETRY cursor ("commission-exception-retry"):
///    rotating keyset over open exceptions by (FirstSeenAtUtc,
///    Id), 200 per pass, wrapping at the end, so unresolvable
///    oldest exceptions cannot starve newer ones. Retry is the
///    re-resolve-as-at-completion / facts re-read legs only —
///    never a current rate retroactively, never auto-waive, never
///    a CurrencyMismatch accrual (except healing an
///    accrual+open-exception anomaly). Unchanged retries do not
///    inflate AttemptCount (material-change counting in the core).
/// 4. REFUND streams ("refunds" progress + "refunds-lookback",
///    BILL-05): the same progress/lookback discipline over Orders
///    refund payment rows keyset (RefundedAtUtc, OrderPaymentId).
///    The progress cursor holds before the first waiting-on-
///    exception/accrual or flag-deferred refund row (in-pass
///    paging continues past it), so recovery/release catch-up
///    posts the reversal however long the wait; terminal rows
///    (outside interval, never completed, waived) and recorded
///    rows are bulk pre-filtered and never count as new work.
///    The refund progress scan starts at the epoch, not the first
///    enablement: a refund recorded before completion/enablement
///    for an order that later completes in-interval is owed a
///    reversal (§6.2), and every other historical row classifies
///    terminal exactly once as the cursor passes it. When the
///    refund port is unregistered the legs are skipped and no
///    refund cursor is written, so a later composition scans
///    from the start instead of past unprocessed rows.
/// 5. ACCRUAL-CREATION REFUND DRIVE (BILL-05 fix cycle P1): a
///    refund scanned terminal before completion sits behind the
///    refund progress cursor, and once it also falls out of the
///    7-day refund lookback (flag pause, late completion, late
///    exception resolution) no refund stream will ever
///    re-present it. Every path that creates or heals an accrual
///    therefore drives ProcessForOrderAsync for that order
///    immediately after — completion hook, sweep scan legs,
///    exception-retry leg here, operator recovery in
///    CommissionBillingService — so the cumulative refunded
///    total at accrual-processing time reverses (§6.2) however
///    the accrual came to stand. Exactly-once is
///    UNIQUE(OrderPaymentId); duplicate drives are receipts,
///    never second reversals.
/// Paging everywhere is driven by the last HISTORY position the
/// facts port reports (purged orders included), never by the
/// number of fact rows returned. Per-order failure isolation: one
/// poison row records LastError, is skipped, never stalls the
/// stream or blocks cursor advance for other orders.
/// </summary>
public sealed class CommissionAccrualProcessor : ICommissionAccrualProcessor
{
    private const int PageSize = 200;
    private const int MaxProgressPagesPerPass = 10;
    private const int MaxLookbackPagesPerPass = 5;
    private const string LookbackStream = "completed-orders-lookback";
    private const string RetryStream = "commission-exception-retry";
    private const string RefundsStream = "refunds";
    private const string RefundsLookbackStream = "refunds-lookback";
    // BILL-06 deferred-head starvation fix: each stream persists
    // TWO positions — the hold (main stream row: retry from
    // before the first deferred/waiting row) and the scan-ahead
    // position (furthest history examined). A pass rechecks a
    // bounded segment from the hold, then spends the rest of
    // its budget scanning ahead, so a permanently deferred head
    // can no longer starve every row behind the page cap.
    private const string ProgressAheadStream = "completed-orders-ahead";
    private const string LookbackAheadStream = "completed-orders-lookback-ahead";
    private const string RefundsAheadStream = "refunds-ahead";
    private const string RefundsLookbackAheadStream = "refunds-lookback-ahead";
    private const string RefundDriveStream = "commission-refund-drives";
    private const int SegmentPagesPerPass = 2;
    private static readonly TimeSpan Lookback = TimeSpan.FromDays(7);

    private readonly CommissionAccrualCore _core;
    private readonly CommissionRefundCore _refunds;

    public CommissionAccrualProcessor(SubscriptionDbContext db, TimeProvider time,
        IFeatureFlagEvaluator? flags = null, ICommissionOrderFactsPort? facts = null,
        CommissionRateResolver? resolver = null,
        ICommissionRefundFactsPort? refundFacts = null)
    {
        _core = new CommissionAccrualCore(db, time, flags, facts, resolver, refundFacts);
        _refunds = new CommissionRefundCore(_core);
    }

    internal CommissionAccrualProcessor(CommissionAccrualCore core)
    {
        _core = core;
        _refunds = new CommissionRefundCore(core);
    }

    public async Task<CommissionProcessingResult> ProcessOrderAsync(
        Guid tenantId, Guid orderId, DateTime? completedAtUtc, CancellationToken ct = default)
    {
        CommissionOrderFacts? facts = null;
        if (_core.FactsPort is not null)
            facts = await _core.FactsPort.GetAsync(orderId, ct);
        if (facts is null)
        {
            // Identity attributable from the hook (tenant + order +
            // completion instant) but money facts unreadable: an
            // OrderFactsMissing exception records what is known.
            // Without a completion instant there is nothing to
            // interval-check — no orphan row.
            if (tenantId == Guid.Empty || orderId == Guid.Empty || completedAtUtc is null)
                return new CommissionProcessingResult("FactsUnattributable", null, null);
            facts = new CommissionOrderFacts(orderId, tenantId, null, null, null, null, null,
                null, null, completedAtUtc);
        }
        else
        {
            if (tenantId != Guid.Empty && facts.TenantId != tenantId)
                return new CommissionProcessingResult("FactsUnattributable", null, null);
            facts = facts with
            {
                CompletedAtUtc = facts.CompletedAtUtc ?? completedAtUtc,
            };
        }
        var result = await _core.ProcessFactsAsync(facts, ct);
        // BILL-05 §6.2: refunds recorded before completion (or
        // before accrual processing) reverse from the cumulative
        // total once the accrual stands. Driving them here makes
        // the completion hook heal a missed refund hook; duplicate
        // delivery is exactly-once by OrderPaymentId. A refund-leg
        // failure propagates to the hook's non-fatal wrapper — the
        // completion and accrual stand, the sweep heals.
        if (AccrualStands(result.Outcome))
            await _refunds.ProcessForOrderAsync(tenantId, orderId, null, ct);
        return result;
    }

    public Task<IReadOnlyList<CommissionRefundResult>> ProcessRefundsAsync(
        Guid tenantId, Guid orderId, Guid? orderPaymentId = null,
        CancellationToken ct = default)
        => _refunds.ProcessForOrderAsync(tenantId, orderId, orderPaymentId, ct);

    /// <summary>Outcomes after which an accrual stands for the
    /// order (created, already standing, or anomaly-healed): the
    /// refund drive owed by every accrual-creation path (class
    /// doc leg 5). Exception/waived/outside/deferred outcomes
    /// owe no drive — no accrual, nothing to reverse against;
    /// the refund stream's waiting/cursor-hold discipline owns
    /// those rows until an accrual stands.</summary>
    private static bool AccrualStands(string outcome)
        => outcome is "Accrued" or "AlreadyAccrued" or "ExceptionAutoClosed";

    /// <summary>Sweep-pass refund drive after an accrual stands:
    /// posts reversals for refund rows the refund streams can no
    /// longer see (terminal-scanned pre-completion, lookback
    /// expired) and folds them into the pass counters. Decided
    /// rows are marked processed so the refund stream legs of
    /// this same pass neither recount nor cursor-hold them;
    /// waiting/deferred/unattributable rows are deliberately
    /// left unmarked, so a stream leg that can still see the row
    /// re-presents it and holds its cursor for catch-up instead
    /// of the drive's non-decision becoming a silent skip.</summary>
    private async Task DriveRefundsAfterAccrualAsync(Pass pass,
        Guid tenantId, Guid orderId, string outcome, CancellationToken ct)
    {
        if (!AccrualStands(outcome)) return;
        var driven = await _refunds.ProcessForOrderDetailedAsync(
            tenantId, orderId, null, ct);
        foreach (var (paymentId, result) in driven)
        {
            if (result.Outcome is "ReversalRecorded" or "AlreadyRecorded"
                or "TerminalNoOp")
                pass.ProcessedRefunds.Add(paymentId);
            pass.RecordRefund(paymentId, result);
        }
    }

    /// <summary>Mutable per-pass counters; NewWork is the cadence
    /// signal (see CommissionSweepResult).</summary>
    private sealed class Pass
    {
        public int Scanned, Accrued, Exceptions, Skips, Deferred, Errors, Retried, NewWork;
        public int RefundsRecorded, RefundsWaiting;
        public string? LastError;
        public HashSet<Guid> ProcessedOrders { get; } = new();
        public HashSet<Guid> ProcessedRefunds { get; } = new();
        private readonly HashSet<Guid> _countedRefunds = new();

        /// <summary>Pass counters count each refund ROW once,
        /// however many legs re-present it in the pass (progress
        /// + lookback + marker rotation). A reversal recorded by
        /// an accrual-creation drive and re-presented by the
        /// refund stream is one recorded row, not two.</summary>
        public void RecordRefund(Guid orderPaymentId, CommissionRefundResult result)
        {
            if (orderPaymentId != Guid.Empty && !_countedRefunds.Add(orderPaymentId))
                return;
            switch (result.Outcome)
            {
                case "ReversalRecorded": RefundsRecorded++; NewWork++; break;
                case "WaitingOnException":
                case "WaitingOnAccrual": RefundsWaiting++; break;
                case "FlagOffDeferred": Deferred++; break;
                case "FactsUnattributable": Errors++; break;
                default: Skips++; break; // AlreadyRecorded / TerminalNoOp
            }
        }

        public void Record(CommissionProcessingResult result)
        {
            switch (result.Outcome)
            {
                case "Accrued": Accrued++; NewWork++; break;
                case "ExceptionOpened":
                case "ExceptionUpdated": Exceptions++; NewWork++; break;
                case "ExceptionAutoClosed": NewWork++; break;
                case "ExceptionUnchanged": break;
                case "FlagOffDeferred": Deferred++; break;
                default: Skips++; break;
            }
        }
    }

    private sealed record ScanOutcome(
        (DateTime Ts, Guid Id)? Persist, bool HitCap, bool CycleComplete, bool HeldDeferred,
        (DateTime Ts, Guid Id)? LastHistory = null);

    public async Task<CommissionSweepResult> SweepAsync(CancellationToken ct = default)
    {
        var db = _core.Db;
        var now = _core.UtcNow;
        if (_core.FactsPort is null)
        {
            await SaveSyncStateAsync(CommissionAccrualCore.CompletedOrdersStream,
                null, null, 0, "commission order facts port is not registered", now, ct);
            return new CommissionSweepResult(0, 0, 0, 0, 0, 1, 0);
        }

        var firstEnablement = await db.CommissionEnablements.IgnoreQueryFilters().AsNoTracking()
            .OrderBy(x => x.FromUtc).Select(x => (DateTime?)x.FromUtc).FirstOrDefaultAsync(ct);
        if (firstEnablement is null)
        {
            // Nothing was ever enabled: history before any interval
            // is never scanned into accruals (Invariant 7).
            return new CommissionSweepResult(0, 0, 0, 0, 0, 0, 0);
        }

        var states = await db.CommissionSyncStates.AsNoTracking()
            .ToDictionaryAsync(x => x.Stream, ct);
        var pass = new Pass();

        // --- 1. Progress scan (BILL-06 two-position discipline,
        // RunStreamAsync): hold position retries the deferred
        // segment, scan-ahead position keeps reaching the newest
        // rows behind a deferred head.
        var hasBacklog = await RunStreamAsync(pass, states,
            CommissionAccrualCore.CompletedOrdersStream, ProgressAheadStream,
            firstEnablement.Value, MaxProgressPagesPerPass,
            resetOnCycleComplete: false,
            (p, from, after, pages, token) => ScanAsync(p, from, after, pages, token),
            now, ct);

        // --- 2. Lookback slice: bounded rotation over the trailing
        // 7 days, same two-position discipline. Skipped while
        // progress is backlogged so the newest rows win the pass.
        // A completed cycle with no hold resets both positions
        // and the next pass restarts at the window start.
        if (!hasBacklog)
        {
            var windowStart = now - Lookback;
            if (windowStart < firstEnablement.Value) windowStart = firstEnablement.Value;
            await RunStreamAsync(pass, states,
                LookbackStream, LookbackAheadStream,
                windowStart, MaxLookbackPagesPerPass,
                resetOnCycleComplete: true,
                (p, from, after, pages, token) => ScanAsync(p, from, after, pages, token),
                now, ct);
        }

        // --- 3. Open-exception retry rotation.
        await RetryExceptionsAsync(pass,
            PositionOf(states.GetValueOrDefault(RetryStream)), now, ct);

        // --- 4. Refund stream (BILL-05): progress + lookback,
        // after the accrual legs, same two-position discipline
        // (waiting/deferred head holds, scan-ahead progresses).
        var refundBacklog = false;
        if (_core.RefundFactsPort is not null)
        {
            refundBacklog = await RunStreamAsync(pass, states,
                RefundsStream, RefundsAheadStream,
                DateTime.UnixEpoch, MaxProgressPagesPerPass,
                resetOnCycleComplete: false,
                (p, from, after, pages, token) => RefundScanAsync(p, from, after, pages, token),
                now, ct);

            if (!refundBacklog && !hasBacklog)
            {
                await RunStreamAsync(pass, states,
                    RefundsLookbackStream, RefundsLookbackAheadStream,
                    now - Lookback, MaxLookbackPagesPerPass,
                    resetOnCycleComplete: true,
                    (p, from, after, pages, token) => RefundScanAsync(p, from, after, pages, token),
                    now, ct);
            }

            // --- 5. Durable pending refund-drive rotation
            // (BILL-06): markers left by a transient drive throw,
            // flag-off deferral or waiting exception are retried
            // in bounded rotation, however old the refund row is.
            await RetryRefundDrivesAsync(pass,
                PositionOf(states.GetValueOrDefault(RefundDriveStream)), now, ct);
        }

        return new CommissionSweepResult(pass.Scanned, pass.Accrued, pass.Exceptions,
            pass.Skips, pass.Deferred, pass.Errors, pass.Retried,
            pass.NewWork, hasBacklog || refundBacklog,
            pass.RefundsRecorded, pass.RefundsWaiting);
    }

    /// <summary>Two-position stream driver (BILL-06 deferred-head
    /// starvation fix). The main stream row persists the HOLD
    /// position (before the first deferred/waiting row); the
    /// *-ahead row persists the furthest history examined. When
    /// hold &lt; ahead, a pass rechecks a bounded segment from
    /// the hold (the deferred rows may have resolved) and spends
    /// the remaining page budget scanning ahead from the ahead
    /// position — so rows behind a permanently deferred head
    /// keep being reached, and the deferred segment keeps being
    /// retried, neither starving the other. Returns backlog:
    /// the ahead scan hit its cap while still advancing.</summary>
    private async Task<bool> RunStreamAsync(Pass pass,
        IReadOnlyDictionary<string, CommissionSyncState> states,
        string mainStream, string aheadStream, DateTime defaultFromUtc,
        int maxPages, bool resetOnCycleComplete,
        Func<Pass, DateTime, (DateTime Ts, Guid Id)?, int, CancellationToken,
            Task<ScanOutcome>> scan,
        DateTime now, CancellationToken ct)
    {
        var holdIn = PositionOf(states.GetValueOrDefault(mainStream));
        var aheadIn = PositionOf(states.GetValueOrDefault(aheadStream)) ?? holdIn;
        var scannedBefore = pass.Scanned;
        (DateTime Ts, Guid Id)? persistHold;
        (DateTime Ts, Guid Id)? persistAhead;
        bool backlog;
        bool cycleComplete;

        if (holdIn is null || aheadIn is null
            || ComparePosition(holdIn.Value, aheadIn.Value) >= 0)
        {
            var outcome = await scan(pass, holdIn?.Ts ?? defaultFromUtc,
                holdIn, maxPages, ct);
            persistHold = MaxPosition(holdIn, outcome.Persist);
            persistAhead = MaxPosition(aheadIn, outcome.LastHistory);
            backlog = outcome.HitCap && persistAhead != aheadIn;
            cycleComplete = outcome.CycleComplete && !outcome.HeldDeferred;
        }
        else
        {
            var segment = await scan(pass, holdIn.Value.Ts, holdIn,
                SegmentPagesPerPass, ct);
            var ahead = await scan(pass, aheadIn.Value.Ts, aheadIn,
                Math.Max(1, maxPages - SegmentPagesPerPass), ct);
            persistAhead = MaxPosition(aheadIn, ahead.LastHistory);
            backlog = ahead.HitCap && persistAhead != aheadIn;
            if (segment.HeldDeferred)
            {
                // Deferred head still stands; hold moves only to
                // just before the first still-deferred row.
                persistHold = MaxPosition(holdIn, segment.Persist);
                cycleComplete = false;
            }
            else if (segment.CycleComplete
                || (segment.LastHistory is { } segLast
                    && ComparePosition(segLast, aheadIn.Value) >= 0))
            {
                // Segment caught up to the ahead position: the
                // hold merges into the ahead scan's own hold.
                persistHold = MaxPosition(aheadIn, ahead.Persist);
                cycleComplete = ahead.CycleComplete && !ahead.HeldDeferred;
            }
            else
            {
                // Segment advanced through decided rows without
                // reaching ahead: hold advances to the segment
                // end, the remainder is rechecked next pass.
                persistHold = MaxPosition(holdIn,
                    segment.LastHistory ?? segment.Persist);
                cycleComplete = false;
            }
        }

        if (resetOnCycleComplete && cycleComplete)
        {
            persistHold = null;
            persistAhead = null;
        }
        await SaveSyncStateAsync(mainStream, persistHold?.Ts, persistHold?.Id,
            pass.Scanned - scannedBefore, pass.LastError, now, ct);
        await SaveSyncStateAsync(aheadStream, persistAhead?.Ts, persistAhead?.Id,
            pass.Scanned - scannedBefore, pass.LastError, now, ct);
        return backlog;
    }

    private static int ComparePosition(
        (DateTime Ts, Guid Id) a, (DateTime Ts, Guid Id) b)
        => a.Ts != b.Ts
            ? a.Ts.CompareTo(b.Ts)
            : string.CompareOrdinal(a.Id.ToString("N"), b.Id.ToString("N"));

    /// <summary>Durable pending refund-drive rotation (BILL-06):
    /// markers ordered (CreatedAtUtc, OrderId), bounded page,
    /// wrapping — a waiting/deferred marker never starves newer
    /// ones, and a decided full drive deletes its marker inside
    /// the refund core. Poison drives count as errors and keep
    /// their marker for the next rotation.</summary>
    private async Task RetryRefundDrivesAsync(Pass pass,
        (DateTime Ts, Guid Id)? cursor, DateTime now, CancellationToken ct)
    {
        var db = _core.Db;
        var selected = await RefundDrivePageAsync(cursor, PageSize, ct);
        if (selected.Count < PageSize && cursor is not null)
        {
            var seen = selected.Select(x => x.OrderId).ToHashSet();
            var head = await RefundDrivePageAsync(null, PageSize - selected.Count, ct);
            selected.AddRange(head.Where(x => !seen.Contains(x.OrderId)));
        }
        (DateTime Ts, Guid Id)? last = null;
        foreach (var marker in selected)
        {
            last = (marker.CreatedAtUtc, marker.OrderId);
            try
            {
                var driven = await _refunds.ProcessForOrderDetailedAsync(
                    marker.TenantId, marker.OrderId, null, ct);
                foreach (var (paymentId, result) in driven)
                {
                    if (result.Outcome is "ReversalRecorded" or "AlreadyRecorded"
                        or "TerminalNoOp")
                        pass.ProcessedRefunds.Add(paymentId);
                    pass.RecordRefund(paymentId, result);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pass.Errors++;
                pass.LastError = Truncate($"{ex.GetType().Name}:{marker.OrderId:N}");
                db.ChangeTracker.Clear();
            }
        }
        await SaveSyncStateAsync(RefundDriveStream, last?.Ts, last?.Id,
            selected.Count, pass.LastError, now, ct);
    }

    private async Task<List<CommissionRefundDrive>> RefundDrivePageAsync(
        (DateTime Ts, Guid Id)? after, int take, CancellationToken ct)
    {
        var query = _core.Db.CommissionRefundDrives.AsNoTracking();
        if (after is { } cursor)
            query = query.Where(x => x.CreatedAtUtc > cursor.Ts
                || (x.CreatedAtUtc == cursor.Ts
                    && x.OrderId.CompareTo(cursor.Id) > 0));
        return await query.OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.OrderId)
            .Take(take).ToListAsync(ct);
    }

    /// <summary>Pre-statement tenant drain (BILL-06, BILL-02
    /// §7.2 step 1): loops the tenant-scoped completion stream
    /// for the interval to the accrual cutoff, retries the
    /// tenant's open exceptions completed before the cutoff,
    /// loops the tenant-scoped refund stream from the interval
    /// start, and drives every pending refund-drive marker for
    /// the tenant — all to exhaustion, never one bounded global
    /// SweepAsync. Errors are counted for the caller to refuse
    /// claiming on; waiting-on-exception refunds and open
    /// exceptions are reported, not fatal (the statement
    /// records the exception count); flag-deferred rows mean
    /// the flag flipped mid-drain and the caller must not claim.</summary>
    internal async Task<(int Errors, int Deferred, int Waiting)> DrainTenantAsync(
        Guid tenantId, CommissionEnablement interval, DateTime accrualCutoffUtc,
        CancellationToken ct)
    {
        if (_core.FactsPort is null)
            throw new InvalidOperationException(
                "Commission order facts port is not registered; statement drain cannot run.");
        // BILL-07 cheap-review item: the refund port fails closed
        // exactly like the facts port. Skipping the refund stream +
        // marker legs silently would let a statement claim gross
        // commission whose reversals nobody could read.
        if (_core.RefundFactsPort is null)
            throw new InvalidOperationException(
                "Commission refund facts port is not registered; statement drain cannot run.");
        var db = _core.Db;
        var pass = new Pass();

        // 1. Completions inside the interval before the cutoff.
        (DateTime Ts, Guid Id)? after = null;
        for (var page = 0; ; page++)
        {
            var result = await _core.FactsPort.ListCompletedForTenantAsync(
                tenantId, interval.FromUtc, accrualCutoffUtc,
                after?.Ts, after?.Id, PageSize, ct);
            pass.Scanned += result.HistoryCount;
            var skip = await PrefilterAsync(result.Rows, ct);
            foreach (var facts in result.Rows)
            {
                if (facts.TenantId != tenantId
                    || skip.Contains(facts.OrderId)
                    || !pass.ProcessedOrders.Add(facts.OrderId))
                {
                    pass.Skips++;
                    continue;
                }
                try
                {
                    var outcome = await _core.ProcessFactsAsync(facts, ct);
                    if (outcome.Outcome == "FactsUnattributable")
                    {
                        pass.Errors++;
                        pass.LastError = Truncate($"unattributable:{facts.OrderId:N}");
                    }
                    else pass.Record(outcome);
                    await DriveRefundsAfterAccrualAsync(pass,
                        tenantId, facts.OrderId, outcome.Outcome, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    pass.Errors++;
                    pass.LastError = Truncate($"{ex.GetType().Name}:{facts.OrderId:N}");
                    db.ChangeTracker.Clear();
                }
            }
            if (result.HistoryCount < PageSize
                || result.LastCompletedAtUtc is not { } lastTs
                || result.LastOrderId is not { } lastId)
                break;
            after = (lastTs, lastId);
        }

        // 2. Open-exception retry for this tenant/interval
        // (re-resolve-as-at-completion / facts re-read legs only;
        // CurrencyMismatch stays waive-only unless healing).
        var exceptionIds = await db.CommissionExceptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status == "Open"
                && !x.IsShadow
                && x.CompletedAtUtc >= interval.FromUtc
                && x.CompletedAtUtc < accrualCutoffUtc
                && (x.Reason != "CurrencyMismatch"
                    || db.CommissionAccruals.IgnoreQueryFilters()
                        .Any(a => a.OrderId == x.OrderId)))
            .OrderBy(x => x.FirstSeenAtUtc).ThenBy(x => x.Id)
            .Select(x => x.Id).ToListAsync(ct);
        foreach (var exceptionId in exceptionIds)
        {
            var exception = await db.CommissionExceptions.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == exceptionId, ct);
            if (exception is null || pass.ProcessedOrders.Contains(exception.OrderId))
                continue;
            pass.ProcessedOrders.Add(exception.OrderId);
            try
            {
                CommissionOrderFacts? fresh = null;
                try { fresh = await _core.FactsPort.GetAsync(exception.OrderId, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    pass.Errors++;
                    pass.LastError = Truncate($"{ex.GetType().Name}:{exception.OrderId:N}");
                    continue;
                }
                var facts = fresh is not null && fresh.TenantId == tenantId
                    ? fresh with { CompletedAtUtc = exception.CompletedAtUtc }
                    : new CommissionOrderFacts(exception.OrderId, tenantId,
                        null, null, null, null, null, null, null,
                        exception.CompletedAtUtc);
                var outcome = await _core.ProcessFactsAsync(facts, ct);
                pass.Record(outcome);
                await DriveRefundsAfterAccrualAsync(pass,
                    tenantId, exception.OrderId, outcome.Outcome, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pass.Errors++;
                pass.LastError = Truncate($"{ex.GetType().Name}:{exception.OrderId:N}");
                db.ChangeTracker.Clear();
            }
        }

        // 3. Tenant refund stream from the interval start to
        // exhaustion (pre-interval refund rows are owned by the
        // marker leg below: accrual creation staged the marker).
        // Port presence is proven fail-closed above.
        {
            (DateTime Ts, Guid Id)? refundAfter = null;
            for (var page = 0; ; page++)
            {
                var result = await _core.RefundFactsPort.ListRefundsForTenantAsync(
                    tenantId, interval.FromUtc,
                    refundAfter?.Ts, refundAfter?.Id, PageSize, ct);
                pass.Scanned += result.RowCount;
                var skip = await RefundPrefilterAsync(result.Rows, ct);
                foreach (var facts in result.Rows)
                {
                    if (skip.Contains(facts.OrderPaymentId)
                        || !pass.ProcessedRefunds.Add(facts.OrderPaymentId))
                    {
                        pass.Skips++;
                        continue;
                    }
                    try
                    {
                        var outcome = await _refunds.ProcessFactAsync(facts, tenantId, ct);
                        if (outcome.Outcome == "FactsUnattributable")
                            pass.LastError = Truncate(
                                $"refund-unattributable:{facts.OrderId:N}");
                        pass.RecordRefund(facts.OrderPaymentId, outcome);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        pass.Errors++;
                        pass.LastError = Truncate($"{ex.GetType().Name}:{facts.OrderId:N}");
                        db.ChangeTracker.Clear();
                    }
                }
                if (result.RowCount < PageSize
                    || result.LastRefundedAtUtc is not { } lastTs
                    || result.LastOrderPaymentId is not { } lastId)
                    break;
                refundAfter = (lastTs, lastId);
            }

            // 4. Every pending drive marker for the tenant.
            var markers = await db.CommissionRefundDrives.AsNoTracking()
                .Where(x => x.TenantId == tenantId)
                .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.OrderId)
                .Select(x => x.OrderId).ToListAsync(ct);
            foreach (var orderId in markers)
            {
                try
                {
                    var driven = await _refunds.ProcessForOrderDetailedAsync(
                        tenantId, orderId, null, ct);
                    foreach (var (paymentId, result) in driven)
                    {
                        if (result.Outcome is "ReversalRecorded" or "AlreadyRecorded"
                            or "TerminalNoOp")
                            pass.ProcessedRefunds.Add(paymentId);
                        pass.RecordRefund(paymentId, result);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    pass.Errors++;
                    pass.LastError = Truncate($"{ex.GetType().Name}:{orderId:N}");
                    db.ChangeTracker.Clear();
                }
            }
        }

        return (pass.Errors, pass.Deferred, pass.RefundsWaiting);
    }

    /// <summary>One keyset scan leg (progress or lookback slice).
    /// Paging follows the port's last history position; a short
    /// history page (or an empty one) completes the cycle. The
    /// persist position holds before the first flag-deferred row;
    /// rows after it are still processed in-pass.</summary>
    private async Task<ScanOutcome> ScanAsync(Pass pass, DateTime fromUtc,
        (DateTime Ts, Guid Id)? after, int maxPages, CancellationToken ct)
    {
        (DateTime Ts, Guid Id)? lastHistory = after;
        (DateTime Ts, Guid Id)? hold = null;
        var previous = after;
        var cycleComplete = false;
        var hitCap = false;

        for (var page = 0; page < maxPages; page++)
        {
            CommissionOrderFactsPage result;
            try
            {
                result = await _core.FactsPort!.ListCompletedAsync(
                    fromUtc, after?.Ts, after?.Id, PageSize, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pass.Errors++;
                pass.LastError = Truncate($"facts-list:{ex.GetType().Name}");
                break;
            }
            pass.Scanned += result.HistoryCount;
            if (result.HistoryCount == 0)
            {
                cycleComplete = true;
                break;
            }

            var skip = await PrefilterAsync(result.Rows, ct);
            foreach (var facts in result.Rows)
            {
                var position = (facts.CompletedAtUtc ?? fromUtc, facts.OrderId);
                if (skip.Contains(facts.OrderId) || !pass.ProcessedOrders.Add(facts.OrderId))
                {
                    pass.Skips++;
                    previous = position;
                    continue;
                }
                try
                {
                    var outcome = await _core.ProcessFactsAsync(facts, ct);
                    if (outcome.Outcome == "FlagOffDeferred")
                        hold ??= previous ?? (position.Item1, Guid.Empty);
                    if (outcome.Outcome == "FactsUnattributable")
                    {
                        pass.Errors++;
                        pass.LastError = Truncate($"unattributable:{facts.OrderId:N}");
                    }
                    else pass.Record(outcome);
                    // Accrual created/healed by this scan leg:
                    // drive its refunds now (leg 5) — a
                    // pre-completion refund row behind the refund
                    // cursor and outside the lookback is invisible
                    // to the refund stream legs below. A drive
                    // failure is this order's poison isolation:
                    // counted, LastError recorded, other orders
                    // proceed; the accrual itself stands.
                    await DriveRefundsAfterAccrualAsync(pass,
                        facts.TenantId, facts.OrderId, outcome.Outcome, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Poison-row isolation: record and move on; the
                    // lookback re-presents it next cycle.
                    pass.Errors++;
                    pass.LastError = Truncate($"{ex.GetType().Name}:{facts.OrderId:N}");
                    _core.Db.ChangeTracker.Clear();
                }
                previous = position;
            }

            if (result.LastCompletedAtUtc is { } lastTs && result.LastOrderId is { } lastId)
            {
                lastHistory = (lastTs, lastId);
                after = lastHistory;
                previous = lastHistory;
            }
            if (result.HistoryCount < PageSize)
            {
                cycleComplete = true;
                break;
            }
            if (page == maxPages - 1) hitCap = true;
        }

        return new ScanOutcome(hold ?? lastHistory, hitCap, cycleComplete, hold is not null, lastHistory);
    }

    /// <summary>One refund keyset scan leg (progress or lookback
    /// slice), mirroring ScanAsync: paging follows the port's last
    /// refund-row position; the persist position holds before the
    /// first waiting (exception/accrual) or flag-deferred row
    /// while in-pass paging continues past it, so one tenant's
    /// wait never starves another's reversals and the held row is
    /// re-presented every pass until recovery/release/waive
    /// decides it. Poison rows record LastError and never stall
    /// the stream.</summary>
    private async Task<ScanOutcome> RefundScanAsync(Pass pass, DateTime fromUtc,
        (DateTime Ts, Guid Id)? after, int maxPages, CancellationToken ct)
    {
        (DateTime Ts, Guid Id)? lastRow = after;
        (DateTime Ts, Guid Id)? hold = null;
        var previous = after;
        var cycleComplete = false;
        var hitCap = false;

        for (var page = 0; page < maxPages; page++)
        {
            CommissionRefundFactsPage result;
            try
            {
                result = await _core.RefundFactsPort!.ListRefundsAsync(
                    fromUtc, after?.Ts, after?.Id, PageSize, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pass.Errors++;
                pass.LastError = Truncate($"refund-facts-list:{ex.GetType().Name}");
                break;
            }
            pass.Scanned += result.RowCount;
            if (result.RowCount == 0)
            {
                cycleComplete = true;
                break;
            }

            var skip = await RefundPrefilterAsync(result.Rows, ct);
            foreach (var facts in result.Rows)
            {
                var position = (facts.RefundedAtUtc, facts.OrderPaymentId);
                if (skip.Contains(facts.OrderPaymentId)
                    || !pass.ProcessedRefunds.Add(facts.OrderPaymentId))
                {
                    pass.Skips++;
                    previous = position;
                    continue;
                }
                try
                {
                    var outcome = await _refunds.ProcessFactAsync(facts, null, ct);
                    if (outcome.Outcome is "WaitingOnException" or "WaitingOnAccrual"
                        or "FlagOffDeferred")
                        hold ??= previous ?? (position.Item1, Guid.Empty);
                    if (outcome.Outcome == "FactsUnattributable")
                        pass.LastError = Truncate($"refund-unattributable:{facts.OrderId:N}");
                    pass.RecordRefund(facts.OrderPaymentId, outcome);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    pass.Errors++;
                    pass.LastError = Truncate($"{ex.GetType().Name}:{facts.OrderId:N}");
                    _core.Db.ChangeTracker.Clear();
                }
                previous = position;
            }

            if (result.LastRefundedAtUtc is { } lastTs
                && result.LastOrderPaymentId is { } lastId)
            {
                lastRow = (lastTs, lastId);
                after = lastRow;
                previous = lastRow;
            }
            if (result.RowCount < PageSize)
            {
                cycleComplete = true;
                break;
            }
            if (page == maxPages - 1) hitCap = true;
        }

        return new ScanOutcome(hold ?? lastRow, hitCap, cycleComplete, hold is not null, lastRow);
    }

    /// <summary>Bulk already-decided filter for one refund page:
    /// rows with a recorded reversal, rows whose order exception
    /// is Waived with no accrual (terminal not-applicable), and
    /// rows with neither accrual nor exception whose order never
    /// completed or completed outside every interval of its
    /// tenant (terminal no-op) need no per-row processing.
    /// Everything else — accrual standing, open exception
    /// (waiting must hold the cursor), in-interval accrue-first —
    /// goes through the refund core, whose in-lock recheck
    /// remains the authority.</summary>
    private async Task<HashSet<Guid>> RefundPrefilterAsync(
        IReadOnlyList<CommissionRefundFacts> rows, CancellationToken ct)
    {
        var skip = new HashSet<Guid>();
        if (rows.Count == 0) return skip;
        var db = _core.Db;
        var paymentIds = rows.Select(x => x.OrderPaymentId).Distinct().ToList();
        var recorded = (await db.CommissionAdjustments.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.OrderPaymentId != null && paymentIds.Contains(x.OrderPaymentId.Value))
            .Select(x => x.OrderPaymentId!.Value)
            .ToListAsync(ct)).ToHashSet();
        var orderIds = rows.Select(x => x.OrderId).Distinct().ToList();
        var accrualOrders = (await db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
            .Where(x => orderIds.Contains(x.OrderId)).Select(x => x.OrderId)
            .ToListAsync(ct)).ToHashSet();
        var exceptions = await db.CommissionExceptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => orderIds.Contains(x.OrderId))
            .Select(x => new { x.OrderId, x.Status }).ToListAsync(ct);
        var exceptionByOrder = exceptions.ToDictionary(x => x.OrderId, x => x.Status);

        var candidates = new List<CommissionRefundFacts>();
        foreach (var facts in rows)
        {
            if (recorded.Contains(facts.OrderPaymentId))
            {
                skip.Add(facts.OrderPaymentId);
                continue;
            }
            var hasAccrual = accrualOrders.Contains(facts.OrderId);
            var hasException = exceptionByOrder.TryGetValue(facts.OrderId, out var status);
            if (!hasAccrual && hasException && status == "Waived")
                skip.Add(facts.OrderPaymentId);
            else if (!hasAccrual && !hasException)
            {
                if (facts.CompletedAtUtc is null || facts.TenantId is null)
                    skip.Add(facts.OrderPaymentId);
                else
                    candidates.Add(facts);
            }
            // Accrual standing or open/resolved exception: the
            // core decides (post / waiting / heal).
        }
        if (candidates.Count == 0) return skip;

        var tenantIds = candidates.Select(x => x.TenantId!.Value).Distinct().ToList();
        var intervals = await db.CommissionEnablements.IgnoreQueryFilters().AsNoTracking()
            .Where(x => tenantIds.Contains(x.TenantId))
            .Select(x => new { x.TenantId, x.FromUtc, x.ToUtc }).ToListAsync(ct);
        foreach (var facts in candidates)
        {
            var completedAt = facts.CompletedAtUtc!.Value;
            var inside = intervals.Any(i => i.TenantId == facts.TenantId
                && i.FromUtc <= completedAt && (i.ToUtc == null || i.ToUtc > completedAt));
            if (!inside) skip.Add(facts.OrderPaymentId);
        }
        return skip;
    }

    /// <summary>Bulk already-processed filter for one page: orders
    /// with an accrual (and no open exception to heal), orders with
    /// any exception (open ones belong to the retry rotation), and
    /// orders completing outside every enablement interval of
    /// their tenant (terminal skip) need no per-order processing.
    /// Everything else — new in-interval orders and the
    /// accrual+open-exception anomaly — goes through the core,
    /// whose in-lock recheck remains the authority; a concurrent
    /// hook/waive/recover between this read and processing is
    /// arbitrated there, never by this filter.</summary>
    private async Task<HashSet<Guid>> PrefilterAsync(
        IReadOnlyList<CommissionOrderFacts> rows, CancellationToken ct)
    {
        var skip = new HashSet<Guid>();
        if (rows.Count == 0) return skip;
        var db = _core.Db;
        var ids = rows.Select(x => x.OrderId).Distinct().ToList();
        var accrualIds = (await db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
            .Where(x => ids.Contains(x.OrderId)).Select(x => x.OrderId)
            .ToListAsync(ct)).ToHashSet();
        var exceptions = await db.CommissionExceptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => ids.Contains(x.OrderId))
            .Select(x => new { x.OrderId, x.Status }).ToListAsync(ct);
        var exceptionByOrder = exceptions.ToDictionary(x => x.OrderId, x => x.Status);

        var candidates = new List<CommissionOrderFacts>();
        foreach (var facts in rows)
        {
            var hasAccrual = accrualIds.Contains(facts.OrderId);
            var hasException = exceptionByOrder.TryGetValue(facts.OrderId, out var status);
            if (hasAccrual && !(hasException && status == "Open")) skip.Add(facts.OrderId);
            else if (!hasAccrual && hasException) skip.Add(facts.OrderId);
            else if (!hasAccrual) candidates.Add(facts);
            // Accrual + open exception: process to heal.
        }
        if (candidates.Count == 0) return skip;

        var tenantIds = candidates.Select(x => x.TenantId).Distinct().ToList();
        var intervals = await db.CommissionEnablements.IgnoreQueryFilters().AsNoTracking()
            .Where(x => tenantIds.Contains(x.TenantId))
            .Select(x => new { x.TenantId, x.FromUtc, x.ToUtc }).ToListAsync(ct);
        foreach (var facts in candidates)
        {
            if (facts.CompletedAtUtc is not { } completedAt) continue;
            var inside = intervals.Any(i => i.TenantId == facts.TenantId
                && i.FromUtc <= completedAt && (i.ToUtc == null || i.ToUtc > completedAt));
            if (!inside) skip.Add(facts.OrderId);
        }
        return skip;
    }

    /// <summary>Rotating open-exception retry: keyset page after
    /// the persisted (FirstSeenAtUtc, Id) position, wrapping to
    /// the head when the tail page is short. Every selected row
    /// advances the rotation whether it resolves, stays
    /// unresolvable, defers on the flag, or errors — bounded work
    /// per pass, no starvation behind unresolvable oldest rows,
    /// no AttemptCount inflation for unchanged retries.</summary>
    private async Task RetryExceptionsAsync(Pass pass,
        (DateTime Ts, Guid Id)? cursor, DateTime now, CancellationToken ct)
    {
        var db = _core.Db;
        var selected = await RetryPageAsync(cursor, PageSize, ct);
        if (selected.Count < PageSize && cursor is not null)
        {
            var seen = selected.Select(x => x.Id).ToHashSet();
            var head = await RetryPageAsync(null, PageSize - selected.Count, ct);
            selected.AddRange(head.Where(x => !seen.Contains(x.Id)));
        }

        (DateTime Ts, Guid Id)? last = null;
        foreach (var exception in selected)
        {
            last = (exception.FirstSeenAtUtc, exception.Id);
            if (pass.ProcessedOrders.Contains(exception.OrderId)) continue;
            pass.Retried++;
            pass.ProcessedOrders.Add(exception.OrderId);
            try
            {
                CommissionOrderFacts? fresh = null;
                try { fresh = await _core.FactsPort!.GetAsync(exception.OrderId, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    pass.Errors++;
                    pass.LastError = Truncate($"{ex.GetType().Name}:{exception.OrderId:N}");
                    continue;
                }
                var facts = fresh is not null && fresh.TenantId == exception.TenantId
                    ? fresh with { CompletedAtUtc = exception.CompletedAtUtc }
                    : new CommissionOrderFacts(exception.OrderId, exception.TenantId,
                        null, null, null, null, null, null, null, exception.CompletedAtUtc);
                var outcome = await _core.ProcessFactsAsync(facts, ct);
                pass.Record(outcome);
                // Retry-created/healed accrual: same refund drive
                // as the scan legs (leg 5). Resolution can land
                // long after the refund row left the refund
                // lookback; without this the reversal waits on a
                // stream that will never re-present it.
                await DriveRefundsAfterAccrualAsync(pass,
                    exception.TenantId, exception.OrderId, outcome.Outcome, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pass.Errors++;
                pass.LastError = Truncate($"{ex.GetType().Name}:{exception.OrderId:N}");
                db.ChangeTracker.Clear();
            }
        }

        // Persist the rotation position even when every selected
        // row was already handled by the scan legs: the cursor is
        // a fairness position, not a work claim. An empty queue
        // resets it so the next exception starts at the head.
        await SaveSyncStateAsync(RetryStream, last?.Ts, last?.Id,
            pass.Retried, pass.LastError, now, ct);
    }

    private async Task<List<CommissionException>> RetryPageAsync(
        (DateTime Ts, Guid Id)? after, int take, CancellationToken ct)
    {
        var db = _core.Db;
        // CurrencyMismatch is waive-only and excluded — unless an
        // accrual already stands beside it, when retry heals the
        // anomaly to ResolvedByAccrual instead of leaving it open.
        var query = db.CommissionExceptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == "Open"
                && (x.Reason != "CurrencyMismatch"
                    || db.CommissionAccruals.IgnoreQueryFilters()
                        .Any(a => a.OrderId == x.OrderId)));
        if (after is { } cursor)
            query = query.Where(x => x.FirstSeenAtUtc > cursor.Ts
                || (x.FirstSeenAtUtc == cursor.Ts && x.Id.CompareTo(cursor.Id) > 0));
        return await query.OrderBy(x => x.FirstSeenAtUtc).ThenBy(x => x.Id)
            .Take(take).ToListAsync(ct);
    }

    private static (DateTime Ts, Guid Id)? PositionOf(CommissionSyncState? state)
        => state?.LastTimestampUtc is { } ts && state.LastId is { } id ? (ts, id) : null;

    /// <summary>Cursor monotonicity: the persisted position never
    /// moves behind the incoming one. Same-instant ordering is
    /// the database's uuid order ("N" ordinal), never
    /// Guid.CompareTo.</summary>
    private static (DateTime Ts, Guid Id)? MaxPosition(
        (DateTime Ts, Guid Id)? a, (DateTime Ts, Guid Id)? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        if (b.Value.Ts != a.Value.Ts) return b.Value.Ts > a.Value.Ts ? b : a;
        return string.CompareOrdinal(
            b.Value.Id.ToString("N"), a.Value.Id.ToString("N")) >= 0 ? b : a;
    }

    private async Task SaveSyncStateAsync(string stream, DateTime? lastTs, Guid? lastId,
        int batchCount, string? lastError, DateTime now, CancellationToken ct)
    {
        var db = _core.Db;
        var state = await db.CommissionSyncStates
            .FirstOrDefaultAsync(x => x.Stream == stream, ct);
        if (state is null)
        {
            state = new CommissionSyncState { Stream = stream };
            db.CommissionSyncStates.Add(state);
        }
        state.LastTimestampUtc = lastTs;
        state.LastId = lastId;
        state.UpdatedAtUtc = now;
        state.LastBatchCount = batchCount;
        state.LastError = lastError;
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    private static string Truncate(string value)
        => value.Length <= 500 ? value : value[..500];
}
