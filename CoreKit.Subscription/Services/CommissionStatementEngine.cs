using System.Data;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Trusted commission statement generator (BILL-06, BILL-02
/// §7): canonical generate-due slices, final/supplemental
/// finals and the non-claiming preview computation. No
/// endpoint until BILL-07 (#15); callers are the enablement
/// close path (final attempt after its own authorization) and
/// BILL-07's generate-due/lifecycle. No caller-supplied period
/// bounds exist: canonical slices derive from the watermark +
/// stored slice-pattern state (monthly 30-day anchor; annual
/// 12×30 + 5-day stub, D1; generating-episode and cycle-switch
/// re-anchors truncate the slice in progress), finals from the
/// closed Live interval's frozen bounds.
///
/// Every claim pass first drains the tenant's completion /
/// exception / refund / pending-drive streams to the cutoff
/// (tenant-scoped, to exhaustion — never one bounded global
/// sweep), then claims in one transaction under the enablement
/// lock + per-tenant money lock
/// (subscription:tenant:{tenantId:N}, §8.5.3 point (a)):
/// provisional statement insert, atomic
/// UPDATE … WHERE StatementId IS NULL … RETURNING claim on
/// PostgreSQL (SQLite fallback select-then-stamp with identical
/// predicates), totals aggregated from the claimed set only,
/// watermark advance, credit mint on a negative net, audit —
/// one transaction or none. Zero-row periods create no
/// statement and advance the watermark; zero-net creates the
/// statement with no invoice; positive issues the commission
/// invoice in the same transaction (BILL-07, §8.1: dedicated
/// path, never CreateInvoiceAsync; credit FIFO commission then
/// overpayment under the money lock; born Paid when credit
/// covers it, no activation leg exists). Pre-BILL-07
/// PendingIssuance statements drain exactly once at the head
/// of every generate pass. Shadow rows are never claimed. A final
/// blocks on open exceptions unless forced (recorded force at
/// close or force+reason here) and on flag-off; blocked finals
/// stay pending by derivation, never by stored state alone.
/// </summary>
internal sealed class CommissionStatementEngine
{
    private readonly SubscriptionDbContext _db;
    private readonly TimeProvider _time;
    private readonly CommissionAccrualCore _core;
    private readonly CommissionAccrualProcessor _processor;

    public CommissionStatementEngine(SubscriptionDbContext db, TimeProvider time,
        IFeatureFlagEvaluator? flags = null, ICommissionOrderFactsPort? facts = null,
        ICommissionRefundFactsPort? refundFacts = null)
    {
        _db = db;
        _time = time;
        _core = new CommissionAccrualCore(db, time, flags, facts, refundFacts: refundFacts);
        _processor = new CommissionAccrualProcessor(_core);
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    private sealed record Context(
        IReadOnlyList<CommissionEnablement> Intervals,
        IReadOnlyList<TenantSubscription> Episodes,
        CommissionTenantState? State)
    {
        public IReadOnlyList<CommissionEnablement> LiveIntervals => Intervals
            .Where(x => x.Mode == CommissionEnablementModes.Live)
            .OrderBy(x => x.FromUtc).ToList();
        public DateTime? Watermark => State?.LastStatementPeriodEndUtc;
    }

    private sealed record SlicePlan(
        CommissionEnablement Interval, DateTime PeriodStartUtc, DateTime PeriodEndUtc,
        TenantSubscription GeneratingEpisode, DateTime AnchorUtc, string Cycle);

    private sealed record FinalCandidate(
        CommissionEnablement Interval, bool HasRows, bool HasOpenExceptions,
        bool FinalIssued);

    private enum ClaimOutcome { Issued, SkippedZero, AlreadyAdvanced, Retry }

    /// <summary>Busy marks a Retry whose cause was SQLite
    /// busy/locked (BILL-11 O4): no winner is proven, so
    /// retry exhaustion driven by it surfaces the honest
    /// blocked reason subscription.commission_claim_busy
    /// instead of returning silently (canonical cap) or
    /// mislabelling the final pending_flag while the flag is
    /// on. Additive vocabulary; unknown-state consumers treat
    /// it generically.</summary>
    private sealed record ClaimResult(ClaimOutcome Outcome,
        CommissionStatementDto? Statement, bool Busy = false);

    private async Task<Context> LoadContextAsync(Guid tenantId, CancellationToken ct)
    {
        var intervals = await _db.CommissionEnablements.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId).OrderBy(x => x.FromUtc).ToListAsync(ct);
        var episodes = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId).ToListAsync(ct);
        var state = await _db.CommissionTenantStates.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        return new Context(intervals, episodes, state);
    }

    // ------------------------------------------------------------------
    // Generate-due (canonical + pending final first)
    // ------------------------------------------------------------------

    internal async Task<CommissionGenerationResult> GenerateDueAsync(
        Guid tenantId, Guid? actorId, CancellationToken ct)
    {
        var generated = new List<CommissionStatementDto>();
        var skippedZero = 0;
        if (!await _core.FlagOnAsync(tenantId, ct))
        {
            var pending = await PendingFinalStateAsync(tenantId, ct);
            return new CommissionGenerationResult(generated, 0,
                pending is null ? "none" : "pending_flag",
                "subscription.commission_disabled");
        }

        // BILL-07: statements left PendingIssuance by BILL-06
        // issue first (oldest period first), exactly once, so
        // their credit spend precedes any newer slice's.
        // BILL-08: the issued count threads into the result —
        // a drain-only pass minted invoices/spent credit and
        // must not report as no-change.
        var backlogIssued = await IssuePendingAsync(tenantId, actorId, ct);

        var drained = new Dictionary<Guid, DateTime>();
        // Discovery drain: unprocessed completions/refunds in the
        // current (open or latest closed) Live interval must be
        // visible to candidate/slice derivation, not only to a
        // claim that was already decided.
        var context = await LoadContextAsync(tenantId, ct);
        var discovery = context.LiveIntervals.LastOrDefault(x => x.ToUtc == null)
            ?? context.LiveIntervals.LastOrDefault();
        if (discovery is not null)
        {
            var blocked = await DrainAsync(tenantId, discovery,
                discovery.ToUtc ?? UtcNow, drained, ct);
            if (blocked is not null)
                return new CommissionGenerationResult(
                    generated, skippedZero, "none", blocked, backlogIssued);
        }

        // BILL-11 O4: remember whether the iteration cap was
        // exhausted by a busy claim, so persistent BUSY returns
        // the honest blocked reason instead of a silent
        // no-change. Loop semantics unchanged (same cap, same
        // re-derive); only the exhausted outcome is labelled.
        var lastClaimBusy = false;
        for (var iteration = 0; iteration < 1000; iteration++)
        {
            lastClaimBusy = false;
            context = await LoadContextAsync(tenantId, ct);
            var now = UtcNow;
            var slice = NextCanonicalSlice(context, now, dueOnly: true);
            var candidate = await FindFinalCandidateAsync(tenantId, context, ct);

            // A due canonical slice inside the candidate's own
            // interval (or an earlier one) issues first; the
            // final then claims the truncated remainder. A
            // pending final from an earlier interval completes
            // before canonical slices of a later interval (§2.2).
            var finalFirst = candidate is not null
                && (slice is null
                    || slice.Interval.FromUtc > candidate.Interval.FromUtc);
            if (finalFirst)
            {
                var (result, blocked) = await GenerateFinalCoreAsync(
                    tenantId, actorId, force: false, reason: null, drained, ct);
                generated.AddRange(result.Generated);
                skippedZero += result.SkippedZeroCount;
                if (blocked is not null)
                    return new CommissionGenerationResult(generated, skippedZero,
                        result.FinalStatement, blocked, backlogIssued);
                continue;
            }
            if (slice is null) break;

            var drainBlocked = await DrainAsync(tenantId, slice.Interval,
                slice.PeriodEndUtc, drained, ct);
            if (drainBlocked is not null)
                return new CommissionGenerationResult(
                    generated, skippedZero, "none", drainBlocked, backlogIssued);
            var claim = await ClaimAsync(tenantId, CommissionStatementKinds.Canonical,
                slice.Interval, slice.PeriodStartUtc, slice.PeriodEndUtc,
                accrualCutoffUtc: slice.PeriodEndUtc,
                adjustmentCutoffUtc: slice.PeriodEndUtc,
                actorId, forceReason: null,
                pattern: (slice.AnchorUtc, slice.Cycle), ct);
            lastClaimBusy = claim.Busy;
            switch (claim.Outcome)
            {
                case ClaimOutcome.Issued:
                    generated.Add(claim.Statement!);
                    break;
                case ClaimOutcome.SkippedZero:
                    skippedZero++;
                    break;
                case ClaimOutcome.AlreadyAdvanced:
                case ClaimOutcome.Retry:
                    // Concurrent generation/disable moved the
                    // ground; re-derive from fresh context. The
                    // iteration cap bounds a pathological race.
                    break;
            }
        }
        return new CommissionGenerationResult(generated, skippedZero, "none",
            lastClaimBusy ? "subscription.commission_claim_busy" : null,
            backlogIssued);
    }

    internal async Task<CommissionGenerationResult> GenerateFinalAsync(
        Guid tenantId, Guid? actorId, bool force, string? reason, CancellationToken ct)
    {
        if (!await _core.FlagOnAsync(tenantId, ct))
        {
            var pending = await PendingFinalStateAsync(tenantId, ct);
            return new CommissionGenerationResult(
                Array.Empty<CommissionStatementDto>(), 0,
                pending is null ? "none" : "pending_flag",
                "subscription.commission_disabled");
        }
        var backlogIssued = await IssuePendingAsync(tenantId, actorId, ct);
        var drained = new Dictionary<Guid, DateTime>();
        var (result, _) = await GenerateFinalCoreAsync(
            tenantId, actorId, force, reason, drained, ct);
        return result with { BacklogIssued = backlogIssued };
    }

    /// <summary>CT-05 (D-176): final statement on episode expiry/
    /// cancellation. Claims [watermark, episodeEnd) as an
    /// EpisodeFinal under the same locks/claim transaction as
    /// every statement — exactly-once by operation key + period
    /// unique + claim stamp; repeated sweeps re-derive to the
    /// standing statement or a zero-row watermark advance. The
    /// Live interval is NOT closed (accrual stays status-blind
    /// for any order that still completes in-interval; late rows
    /// claim on the next statement). Open exceptions completed
    /// before episode end block, mirroring the interval final —
    /// the sweep retries, the operator recovers/waives. Flag-off
    /// generates nothing (born-dark: automation never enables
    /// charging).</summary>
    internal async Task<CommissionGenerationResult> GenerateEpisodeFinalAsync(
        Guid tenantId, DateTime episodeEndUtc, Guid? actorId, CancellationToken ct)
    {
        var empty = Array.Empty<CommissionStatementDto>();
        if (!await _core.FlagOnAsync(tenantId, ct))
            return new CommissionGenerationResult(empty, 0, "pending_flag",
                "subscription.commission_disabled");
        var backlogIssued = await IssuePendingAsync(tenantId, actorId, ct);
        // Due canonical slices first (they may already cover the
        // episode end); the episode final then claims the remainder.
        var due = await GenerateDueAsync(tenantId, actorId, ct);
        var generated = due.Generated.ToList();
        var skippedZero = due.SkippedZeroCount;
        backlogIssued += due.BacklogIssued;
        if (due.BlockedReason is not null)
            return due with { BacklogIssued = backlogIssued };

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var context = await LoadContextAsync(tenantId, ct);
            var interval = context.LiveIntervals.LastOrDefault(
                x => x.FromUtc < episodeEndUtc
                    && (x.ToUtc == null || x.ToUtc > (context.Watermark ?? x.FromUtc)));
            if (interval is null)
                return new CommissionGenerationResult(generated, skippedZero,
                    "none", null, backlogIssued);
            var start = context.Watermark is { } w && w > interval.FromUtc
                ? w : interval.FromUtc;
            if (start >= episodeEndUtc)
                return new CommissionGenerationResult(generated, skippedZero,
                    generated.Count > 0 ? "issued" : "none", null, backlogIssued);
            var drained = new Dictionary<Guid, DateTime>();
            var drainBlocked = await DrainAsync(tenantId, interval,
                episodeEndUtc, drained, ct);
            if (drainBlocked is not null)
                return new CommissionGenerationResult(generated, skippedZero,
                    "none", drainBlocked, backlogIssued);
            var openExceptions = await CommissionStatementCore
                .OpenLiveExceptions(_db, tenantId, episodeEndUtc)
                .AnyAsync(x => x.CompletedAtUtc >= interval.FromUtc, ct);
            if (openExceptions)
                return new CommissionGenerationResult(generated, skippedZero,
                    "pending_exceptions",
                    "subscription.commission_pending_exceptions", backlogIssued);
            var claim = await ClaimAsync(tenantId,
                CommissionStatementKinds.EpisodeFinal, interval,
                start, episodeEndUtc,
                accrualCutoffUtc: episodeEndUtc,
                adjustmentCutoffUtc: episodeEndUtc,
                actorId, forceReason: "episode expiry/cancellation final (CT-05)",
                pattern: null, ct);
            switch (claim.Outcome)
            {
                case ClaimOutcome.Issued:
                    generated.Add(claim.Statement!);
                    return new CommissionGenerationResult(generated, skippedZero,
                        "issued", null, backlogIssued);
                case ClaimOutcome.SkippedZero:
                    return new CommissionGenerationResult(generated,
                        skippedZero + 1, "none", null, backlogIssued);
                default:
                    break; // race: re-derive
            }
        }
        return new CommissionGenerationResult(generated, skippedZero,
            "pending", "subscription.commission_claim_busy", backlogIssued);
    }

    private async Task<(CommissionGenerationResult Result, string? Blocked)>
        GenerateFinalCoreAsync(Guid tenantId, Guid? actorId, bool force,
            string? reason, Dictionary<Guid, DateTime> drained, CancellationToken ct)
    {
        // Concurrent generation loser re-derives (candidate gone
        // or rows claimed) instead of surfacing a unique race:
        // repeated generation returns the existing outcome (§7.2.6).
        for (var attempt = 0; ; attempt++)
        {
            var (result, blocked, retry) = await GenerateFinalOnceAsync(
                tenantId, actorId, force, reason, drained, ct);
            if (!retry || attempt >= 2) return (result, blocked);
        }
    }

    private async Task<(CommissionGenerationResult Result, string? Blocked, bool Retry)>
        GenerateFinalOnceAsync(Guid tenantId, Guid? actorId, bool force,
            string? reason, Dictionary<Guid, DateTime> drained, CancellationToken ct)
    {
        // Drain the latest closed Live interval first so late
        // completions/reversals are visible to the derivation
        // (supplemental-final discovery), then derive.
        var context = await LoadContextAsync(tenantId, ct);
        var latestClosed = context.LiveIntervals.LastOrDefault(x => x.ToUtc != null);
        if (latestClosed is not null)
        {
            var drainBlocked = await DrainAsync(tenantId, latestClosed,
                latestClosed.ToUtc!.Value, drained, ct);
            if (drainBlocked is not null)
                return (new CommissionGenerationResult(
                    Array.Empty<CommissionStatementDto>(), 0, "pending_flag", drainBlocked),
                    drainBlocked, false);
            context = await LoadContextAsync(tenantId, ct);
        }

        var candidate = await FindFinalCandidateAsync(tenantId, context, ct);
        if (candidate is null)
        {
            await AdvanceWatermarkForZeroSupplementalAsync(tenantId, context, ct);
            return (new CommissionGenerationResult(
                Array.Empty<CommissionStatementDto>(), 0, "none", null), null, false);
        }

        var interval = candidate.Interval;
        var drainBlocked2 = await DrainAsync(tenantId, interval,
            interval.ToUtc!.Value, drained, ct);
        if (drainBlocked2 is not null)
            return (new CommissionGenerationResult(
                Array.Empty<CommissionStatementDto>(), 0, "pending_flag", drainBlocked2),
                drainBlocked2, false);

        // Exception block is re-read after the drain: recovery
        // during drain may have cleared the queue.
        var openExceptions = await CommissionStatementCore
            .OpenLiveExceptions(_db, tenantId, interval.ToUtc!.Value)
            .AnyAsync(x => x.CompletedAtUtc >= interval.FromUtc, ct);
        var forced = force || interval.FinalForceRequested;
        if (openExceptions && !forced)
            return (new CommissionGenerationResult(
                Array.Empty<CommissionStatementDto>(), 0,
                "pending_exceptions", "subscription.commission_final_exceptions"),
                "subscription.commission_final_exceptions", false);

        context = await LoadContextAsync(tenantId, ct);
        var now = UtcNow;
        var finalIssued = await _db.CommissionStatements.IgnoreQueryFilters()
            .AsNoTracking().AnyAsync(s => s.SourceEnablementId == interval.Id
                && s.Kind == CommissionStatementKinds.Final, ct);
        var watermark = context.Watermark;
        string kind;
        DateTime periodStart, periodEnd;
        // Supplemental-final periodEnd floor is periodStart + 1µs
        // (10 ticks), never 1 tick: PostgreSQL timestamptz
        // resolves to 1µs, so a same-instant 1-tick end rounds
        // back to periodStart on store and
        // CK_SUB_CommissionStatements_Period (End > Start)
        // refuses the save.
        if (!finalIssued && watermark is { } pastClose
            && pastClose >= interval.ToUtc!.Value)
        {
            // Canonical slices already statemented the whole
            // interval; late rows are supplemental territory
            // ([watermark, generation instant)), never a Final
            // with reset bounds colliding with the canonical
            // period unique.
            kind = CommissionStatementKinds.SupplementalFinal;
            periodStart = pastClose;
            periodEnd = now > periodStart ? now : periodStart.AddTicks(10);
        }
        else if (!finalIssued)
        {
            kind = CommissionStatementKinds.Final;
            periodStart = watermark is { } w && w > interval.FromUtc
                ? w : interval.FromUtc;
            periodEnd = interval.ToUtc!.Value;
        }
        else
        {
            kind = CommissionStatementKinds.SupplementalFinal;
            periodStart = watermark is { } w && w > interval.ToUtc!.Value
                ? w : interval.ToUtc!.Value;
            periodEnd = now > periodStart ? now : periodStart.AddTicks(10);
        }

        // BILL-11 deferred-final spin fix: Live opened before
        // the first episode starts and closed (disable or
        // Live→Shadow) before it starts, generate-due called
        // before the episode start. No generating episode exists
        // at the period start or now, so ClaimAsync would
        // deterministically Retry — exhausting the final attempts
        // with a mislabelled pending_flag (the flag is on) and
        // spinning generate-due to its iteration cap. This is a
        // distinct honest pending state, decided before any
        // claim transaction: pending_episode, blocked reason
        // set so generate-due returns promptly instead of
        // re-deriving the same candidate. Nothing is claimed;
        // the final stays pending by derivation (attention still
        // counts it) and issues with its frozen bounds once an
        // episode has started.
        if (CommissionStatementCore.GeneratingEpisode(
                context.Episodes, periodStart) is null
            && CommissionStatementCore.GeneratingEpisode(
                context.Episodes, now) is null)
            return (new CommissionGenerationResult(
                Array.Empty<CommissionStatementDto>(), 0,
                "pending_episode",
                "subscription.commission_pending_episode"),
                "subscription.commission_pending_episode", false);

        var claim = await ClaimAsync(tenantId, kind, interval,
            periodStart, periodEnd,
            accrualCutoffUtc: interval.ToUtc!.Value,
            adjustmentCutoffUtc: now,
            actorId,
            forceReason: forced
                ? reason ?? "final forced past open exceptions at interval close"
                : reason,
            pattern: null, ct);
        if (claim.Outcome == ClaimOutcome.SkippedZero && forced
            && !interval.FinalForceRequested)
        {
            // P1-1: persist a GenerateFinal-supplied force on the
            // zero-row outcome, so derivation (candidate/attention/
            // preview) treats the exception-blocked final as decided
            // exactly as a close-recorded force does. The save guard
            // admits this one false→true move on a closed Live row.
            var row = await _db.CommissionEnablements.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == interval.Id, ct);
            if (row is not null && !row.FinalForceRequested)
            {
                row.FinalForceRequested = true;
                await _db.SaveChangesAsync(ct);
                _db.ChangeTracker.Clear();
            }
        }
        return claim.Outcome switch
        {
            ClaimOutcome.Issued => (new CommissionGenerationResult(
                new[] { claim.Statement! }, 0, "issued", null), null, false),
            ClaimOutcome.SkippedZero => (new CommissionGenerationResult(
                Array.Empty<CommissionStatementDto>(), 1, "none", null), null, false),
            // Busy claim (BILL-11 O4): re-derives like a race
            // loser, but exhaustion must not mislabel the final
            // pending_flag while the flag is on — it is plain
            // pending, blocked on the busy claim. The blocked
            // reason rides both the result and the tuple so
            // generate-due returns it after the final attempts.
            _ when claim.Busy => (new CommissionGenerationResult(
                Array.Empty<CommissionStatementDto>(), 0, "pending",
                "subscription.commission_claim_busy"),
                "subscription.commission_claim_busy", true),
            // Concurrent loser re-derives; the interim value is a spec
            // pending value, never the BILL-04 generic "pending".
            _ => (new CommissionGenerationResult(
                Array.Empty<CommissionStatementDto>(), 0, "pending_flag", null), null, true),
        };
    }

    private async Task<string?> DrainAsync(Guid tenantId,
        CommissionEnablement interval, DateTime accrualCutoffUtc,
        Dictionary<Guid, DateTime> drained, CancellationToken ct)
    {
        if (drained.TryGetValue(interval.Id, out var already)
            && already >= accrualCutoffUtc)
            return null;
        try
        {
            var (errors, deferred, _) = await _processor.DrainTenantAsync(
                tenantId, interval, accrualCutoffUtc, ct);
            drained[interval.Id] = accrualCutoffUtc;
            if (deferred > 0) return "subscription.commission_disabled";
            return errors > 0 ? "subscription.commission_drain_failed" : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Facts port absent/failing: claiming partial would
            // understate the statement. Refuse; nothing claimed.
            return "subscription.commission_drain_failed";
        }
    }

    /// <summary>Zero-row supplemental watermark rule (§7.3):
    /// advance to the generation instant only when no Live
    /// interval is open (never jump past a live slice).</summary>
    private async Task AdvanceWatermarkForZeroSupplementalAsync(
        Guid tenantId, Context context, CancellationToken ct)
    {
        if (context.LiveIntervals.Any(x => x.ToUtc == null)) return;
        if (context.State is null || context.Watermark is not { } watermark) return;
        var now = UtcNow;
        if (watermark >= now) return;
        if (NextCanonicalSlice(context, now, dueOnly: true) is not null) return;
        var state = await _db.CommissionTenantStates.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (state is null) return;
        state.LastStatementPeriodEndUtc = now;
        state.UpdatedAtUtc = now;
        await _db.SaveChangesAsync(ct);
        _db.ChangeTracker.Clear();
    }

    // ------------------------------------------------------------------
    // Period derivation
    // ------------------------------------------------------------------

    private SlicePlan? NextCanonicalSlice(Context context, DateTime now, bool dueOnly)
    {
        var live = context.LiveIntervals;
        if (live.Count == 0) return null;
        var start = context.Watermark ?? live[0].FromUtc;
        var interval = live.FirstOrDefault(x => x.FromUtc <= start
            && (x.ToUtc == null || x.ToUtc > start));
        if (interval is null)
        {
            // Watermark in a shadow/disabled gap (or before the
            // first Live interval): the next slice starts at the
            // next Live FromUtc — a period never spans a gap and
            // never claims pre-enablement days (§2.2).
            interval = live.FirstOrDefault(x => x.FromUtc > start);
            if (interval is null) return null;
            start = interval.FromUtc;
        }

        // Live opened before the first episode starts (the
        // enablement precondition accepts the latest episode,
        // future-dated included): no generating episode exists
        // at the interval FromUtc, so derivation from there
        // would stick forever. Advance the start to the first
        // episode start inside this interval — the first slice
        // is anchored there, and accruals completed inside the
        // interval before it claim on that slice as late lines
        // (claim lower bound is interval FromUtc, exactly once
        // via StatementId IS NULL). An episode starting at or
        // after the interval close is final territory, never a
        // canonical slice of this interval (BILL-10 P1-2).
        if (CommissionStatementCore.GeneratingEpisode(
                context.Episodes, start) is null)
        {
            var firstStart = CommissionStatementCore
                .FirstEpisodeStartAfter(context.Episodes, start);
            if (firstStart is not { } episodeStart
                || (interval.ToUtc is { } close
                    && episodeStart >= close))
                return null;
            start = episodeStart;
        }

        // The slice derivation itself is the shared §7.1 core
        // (generating episode at the slice start, re-anchors,
        // successor/cycle-switch truncation) — the tenant
        // current-period read iterates the same derivation, so
        // display and generation cannot drift (P2-1).
        var slice = CommissionStatementCore.DeriveCanonicalSlice(
            context.Episodes, context.State?.SlicePatternAnchorUtc,
            context.State?.SlicePatternCycle, start);
        if (slice is null) return null;

        // Interval close truncates the final period (§7.3): a
        // slice ending past ToUtc is final territory, not
        // canonical. A slice ending exactly at ToUtc is a full
        // canonical slice.
        if (interval.ToUtc is { } to && to < slice.PeriodEndUtc)
            return null;
        if (dueOnly && slice.PeriodEndUtc > now) return null;

        return new SlicePlan(interval, slice.PeriodStartUtc,
            slice.PeriodEndUtc, slice.GeneratingEpisode,
            slice.PatternAnchorUtc, slice.PatternCycle);
    }

    private async Task<FinalCandidate?> FindFinalCandidateAsync(
        Guid tenantId, Context context, CancellationToken ct)
    {
        var live = context.LiveIntervals;
        foreach (var interval in live.Where(x => x.ToUtc != null))
        {
            var hasRows = await CommissionStatementCore.ClaimableAccruals(
                    _db, tenantId, interval, interval.ToUtc!.Value).AnyAsync(ct)
                || await CommissionStatementCore.ClaimableAdjustments(
                    _db, tenantId, interval, DateTime.MaxValue).AnyAsync(ct);
            var finalIssued = await _db.CommissionStatements.IgnoreQueryFilters()
                .AsNoTracking().AnyAsync(s => s.SourceEnablementId == interval.Id
                    && s.Kind == CommissionStatementKinds.Final, ct);
            var hasExceptions = await CommissionStatementCore
                .OpenLiveExceptions(_db, tenantId, interval.ToUtc!.Value)
                .AnyAsync(x => x.CompletedAtUtc >= interval.FromUtc, ct);
            var zeroFinalNeeded = !finalIssued
                && ((context.Watermark is { } w
                        && w >= interval.FromUtc && w < interval.ToUtc!.Value)
                    || (context.Watermark is null
                        && live[0].Id == interval.Id));
            // P1-1: the exception leg only pends an UNFORCED final.
            // A forced final with zero claimable rows is decided by
            // the zero-row claim (watermark advances, force persists);
            // counting it pending forever would leave attention/
            // preview/generate-due prompting for a final that can
            // never issue. Late recovered rows re-pend via hasRows
            // as a supplemental final.
            var actionable = hasRows
                || (hasExceptions && !finalIssued && !interval.FinalForceRequested);
            // BILL-11 P2-2: a zero-row candidate that exists only
            // via zeroFinalNeeded (nothing owed, no unforced open
            // exception — including the forced-exception-only
            // close, which the operator already decided) must not
            // surface as pending_episode while no generating
            // episode has started: the pending-final queue count
            // (PendingFinalCountAsync, rows/unforced-exceptions
            // only) reads 0 for it, so surfacing an actionable
            // pending final disagreed with the count. Skip it —
            // disable/preview/generate-due answer the honest
            // none — until an episode starts, when the zero-row
            // final derivation resumes and generate-due decides
            // it as a zero-row skip. Row-bearing and
            // unforced-exception candidates are actionable and
            // still surface (pending_episode / pending_exceptions)
            // and count, so surfacing and count agree.
            if (!actionable && zeroFinalNeeded
                && CommissionStatementCore.GeneratingEpisode(
                    context.Episodes, interval.FromUtc) is null
                && CommissionStatementCore.GeneratingEpisode(
                    context.Episodes, UtcNow) is null)
                continue;
            if (actionable || zeroFinalNeeded)
                return new FinalCandidate(interval, hasRows, hasExceptions, finalIssued);
        }
        return null;
    }

    /// <summary>Derived pending-final state for one tenant in
    /// the preview wire vocabulary (BILL-08, additive BILL-11):
    /// pending_flag | pending_exceptions | pending_episode |
    /// pending | null. Flag-off and exception blocks keep their
    /// precedence (the actionable blockers); pending_episode is
    /// the no-generating-episode state (Live closed before the
    /// first episode starts, still before its start — the same
    /// predicate GenerateFinalOnceAsync decides on). Never reads
    /// stored FinalStatementState (whose column keeps PascalCase
    /// values).</summary>
    internal async Task<string?> PendingFinalStateAsync(
        Guid tenantId, CancellationToken ct)
    {
        var context = await LoadContextAsync(tenantId, ct);
        var candidate = await FindFinalCandidateAsync(tenantId, context, ct);
        if (candidate is null) return null;
        if (!await _core.FlagOnAsync(tenantId, ct)) return "pending_flag";
        if (candidate.HasOpenExceptions && !candidate.FinalIssued
            && !candidate.Interval.FinalForceRequested)
            return "pending_exceptions";
        if (CommissionStatementCore.GeneratingEpisode(
                context.Episodes, candidate.Interval.FromUtc) is null
            && CommissionStatementCore.GeneratingEpisode(
                context.Episodes, UtcNow) is null)
            return "pending_episode";
        return "pending";
    }

    // ------------------------------------------------------------------
    // Atomic claim
    // ------------------------------------------------------------------

    private async Task<ClaimResult> ClaimAsync(Guid tenantId, string kind,
        CommissionEnablement interval, DateTime periodStartUtc, DateTime periodEndUtc,
        DateTime accrualCutoffUtc, DateTime adjustmentCutoffUtc,
        Guid? actorId, string? forceReason,
        (DateTime AnchorUtc, string Cycle)? pattern, CancellationToken ct)
    {
        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var now = UtcNow;
            await using var tx = _db.Database.ProviderName
                    == CommissionAccrualCore.NpgsqlProviderName
                ? await _db.Database.BeginTransactionAsync(
                    IsolationLevel.ReadCommitted, ct)
                : await _db.Database.BeginTransactionAsync(ct);
            try
            {
                if (_db.Database.ProviderName == CommissionAccrualCore.NpgsqlProviderName)
                {
                    // Enablement lock first (interval transitions
                    // serialize with generation), then the
                    // per-tenant money lock (§8.5.3 point (a)).
                    // No path takes money → enablement, so the
                    // ordering cannot deadlock.
                    var enablementKey =
                        $"subscription:commission-enablement:{tenantId:N}";
                    await _db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT pg_advisory_xact_lock(hashtextextended({enablementKey}, 0))", ct);
                    var moneyKey = $"subscription:tenant:{tenantId:N}";
                    await _db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT pg_advisory_xact_lock(hashtextextended({moneyKey}, 0))", ct);
                }

                // Re-read ground truth inside the locks.
                var freshInterval = await _db.CommissionEnablements
                    .IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == interval.Id, ct);
                if (freshInterval is null
                    || freshInterval.FromUtc != interval.FromUtc
                    || freshInterval.ToUtc != interval.ToUtc)
                {
                    await tx.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    return new ClaimResult(ClaimOutcome.Retry, null);
                }
                interval = freshInterval;

                var state = await _db.CommissionTenantStates.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
                if (kind == CommissionStatementKinds.Canonical
                    && state?.LastStatementPeriodEndUtc is { } watermark
                    && watermark >= periodEndUtc)
                {
                    await tx.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    return new ClaimResult(ClaimOutcome.AlreadyAdvanced, null);
                }

                var episodes = await _db.Subscriptions.IgnoreQueryFilters()
                    .AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync(ct);
                var generating = CommissionStatementCore.GeneratingEpisode(
                    episodes, periodStartUtc)
                    ?? CommissionStatementCore.GeneratingEpisode(episodes, now);
                if (generating is null)
                {
                    await tx.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    return new ClaimResult(ClaimOutcome.Retry, null);
                }

                var openExceptionCount = await CommissionStatementCore
                    .OpenLiveExceptions(_db, tenantId, accrualCutoffUtc)
                    .CountAsync(x => x.CompletedAtUtc >= interval.FromUtc, ct);

                var operationKey = kind switch
                {
                    CommissionStatementKinds.Canonical =>
                        $"commission:{generating.Id:N}:{periodStartUtc.Ticks}",
                    CommissionStatementKinds.EpisodeFinal =>
                        $"commission:{generating.Id:N}:episode-final:{periodEndUtc.Ticks}",
                    _ => $"commission:{generating.Id:N}:final:{periodEndUtc.Ticks}",
                };
                // CT-08 (D-176): human statement number, per-tenant
                // sequence assigned inside the claim transaction
                // under the money lock; the unique index arbitrates
                // any race the lock does not cover (SQLite), and
                // the retry re-derives. A zero-row claim deletes
                // its provisional row, so its number is reused by
                // the next real statement — numbers name issued
                // statements only, gapless per tenant.
                var statementSeq = await _db.CommissionStatements
                    .IgnoreQueryFilters().AsNoTracking()
                    .CountAsync(x => x.TenantId == tenantId, ct) + 1;
                var statement = new CommissionStatement
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    SubscriptionId = generating.Id,
                    Kind = kind,
                    SourceEnablementId = kind == CommissionStatementKinds.Canonical
                        ? null : interval.Id,
                    OperationKey = operationKey,
                    PeriodStartUtc = periodStartUtc,
                    PeriodEndUtc = periodEndUtc,
                    Currency = "PKR",
                    Status = "Issued",
                    IssuanceState = CommissionStatementIssuanceStates.NotRequired,
                    IssuedAtUtc = now,
                    CreatedBy = actorId,
                    StatementNumber = $"DK-COM-{now:yyyyMMdd}-{statementSeq:D4}",
                };
                _db.CommissionStatements.Add(statement);
                await _db.SaveChangesAsync(ct);

                var (accrualRows, adjustmentRows) = await ClaimRowsAsync(
                    tenantId, interval, statement.Id, now,
                    accrualCutoffUtc, adjustmentCutoffUtc, ct);
                var claimedCount = accrualRows.Count + adjustmentRows.Count;

                // Watermark + pattern advance in the same
                // transaction, statement or zero-row skip alike.
                state ??= new CommissionTenantState
                {
                    TenantId = tenantId,
                    SlicePatternAnchorUtc = pattern?.AnchorUtc ?? generating.StartsAtUtc,
                    SlicePatternCycle = pattern?.Cycle
                        ?? generating.BillingCycle.ToString(),
                };
                if (_db.Entry(state).State == EntityState.Detached)
                    _db.CommissionTenantStates.Add(state);
                if (pattern is { } patternState)
                {
                    state.SlicePatternAnchorUtc = patternState.AnchorUtc;
                    state.SlicePatternCycle = patternState.Cycle;
                }
                state.UpdatedAtUtc = now;
                var openLive = await _db.CommissionEnablements.IgnoreQueryFilters()
                    .AsNoTracking().AnyAsync(x => x.TenantId == tenantId
                        && x.Mode == CommissionEnablementModes.Live
                        && x.ToUtc == null, ct);
                state.LastStatementPeriodEndUtc = kind switch
                {
                    CommissionStatementKinds.Canonical => periodEndUtc,
                    CommissionStatementKinds.Final
                        or CommissionStatementKinds.EpisodeFinal =>
                        state.LastStatementPeriodEndUtc is { } w && w > periodEndUtc
                            ? w : periodEndUtc,
                    // Supplemental: advance only with no Live
                    // interval open; never jump a live slice.
                    _ => !openLive
                        && (state.LastStatementPeriodEndUtc is null
                            || state.LastStatementPeriodEndUtc < periodEndUtc)
                        ? periodEndUtc
                        : state.LastStatementPeriodEndUtc,
                };

                if (claimedCount == 0)
                {
                    // Zero-row period: no statement row survives,
                    // watermark advances (§7.3).
                    await _db.CommissionStatements.IgnoreQueryFilters()
                        .Where(x => x.Id == statement.Id).ExecuteDeleteAsync(ct);
                    _db.Entry(statement).State = EntityState.Detached;
                    await _db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                    _db.ChangeTracker.Clear();
                    return new ClaimResult(ClaimOutcome.SkippedZero, null);
                }

                var accrualAmounts = accrualRows.Select(x => x.Amount).ToList();
                var (gross, reversals, manualNet, preCredit) =
                    CommissionStatementCore.Totals(accrualAmounts, adjustmentRows);
                // CT-02 (D-176): trial split from the claimed set's
                // snapshot flags; foots to gross by construction.
                statement.TrialGrossCommission = accrualRows
                    .Where(x => x.IsTrial).Sum(x => x.Amount);
                statement.NonTrialGrossCommission =
                    gross - statement.TrialGrossCommission;
                statement.GrossCommission = gross;
                statement.ReversalTotal = reversals;
                statement.ManualAdjustmentNet = manualNet;
                statement.PreCreditNetAmount = preCredit;
                statement.CreditEarned = preCredit < 0 ? -preCredit : 0m;
                statement.AccrualCount = accrualRows.Count;
                statement.AdjustmentCount = adjustmentRows.Count;
                statement.OpenExceptionCountAtIssue = openExceptionCount;

                // BILL-07 issuance (§8.1) in the claim transaction:
                // credit FIFO computed under the money lock, the
                // invoice row saved before the statement's
                // InvoiceId stamp (FK order), applications staged
                // after it. Born Paid when credit covers the net;
                // no subscription leg exists on this path.
                IssuancePlan? issuance = null;
                if (preCredit > 0)
                    issuance = await PrepareIssuanceAsync(tenantId, generating,
                        statement.Id, periodStartUtc, periodEndUtc, preCredit,
                        accrualRows.Count, now, ct);
                statement.IssuanceState = preCredit > 0
                    ? CommissionStatementIssuanceStates.Issued
                    : CommissionStatementIssuanceStates.NotRequired;
                statement.InvoiceId = issuance?.Invoice.Id;
                statement.DueAtUtc = issuance?.Invoice.DueAtUtc;
                statement.CommissionCreditApplied =
                    issuance?.CommissionApplied ?? 0m;
                statement.OverpaymentCreditApplied =
                    issuance?.OverpaymentApplied ?? 0m;
                statement.AmountDueAtIssue = issuance?.AmountDue ?? 0m;
                if (issuance is not null)
                {
                    // Detach before the invoice save: the statement
                    // row is completed by ExecuteUpdate below (the
                    // save guard refuses tracked statement edits,
                    // and this is the same uncommitted insert).
                    _db.Entry(statement).State = EntityState.Detached;
                    _db.Invoices.Add(issuance.Invoice);
                    await _db.SaveChangesAsync(ct);
                    StageIssuanceCredits(tenantId, statement.Id, issuance,
                        actorId, now);
                }

                // Totals finalize by set-based update inside the
                // claim transaction (the EF save guard rightly
                // refuses statement edits after commit; this is
                // the same uncommitted insert being completed,
                // and ExecuteUpdate does not pass SaveChanges).
                var trialGross = statement.TrialGrossCommission;
                var nonTrialGross = statement.NonTrialGrossCommission;
                var creditEarned = statement.CreditEarned;
                var amountDue = statement.AmountDueAtIssue;
                var accrualCount = statement.AccrualCount;
                var adjustmentCount = statement.AdjustmentCount;
                var issuanceState = statement.IssuanceState;
                var invoiceId = statement.InvoiceId;
                var dueAtUtc = statement.DueAtUtc;
                var commissionApplied = statement.CommissionCreditApplied;
                var overpaymentApplied = statement.OverpaymentCreditApplied;
                await _db.CommissionStatements.IgnoreQueryFilters()
                    .Where(x => x.Id == statement.Id)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.GrossCommission, gross)
                        .SetProperty(x => x.TrialGrossCommission, trialGross)
                        .SetProperty(x => x.NonTrialGrossCommission, nonTrialGross)
                        .SetProperty(x => x.ReversalTotal, reversals)
                        .SetProperty(x => x.ManualAdjustmentNet, manualNet)
                        .SetProperty(x => x.PreCreditNetAmount, preCredit)
                        .SetProperty(x => x.CreditEarned, creditEarned)
                        .SetProperty(x => x.AmountDueAtIssue, amountDue)
                        .SetProperty(x => x.AccrualCount, accrualCount)
                        .SetProperty(x => x.AdjustmentCount, adjustmentCount)
                        .SetProperty(x => x.OpenExceptionCountAtIssue,
                            openExceptionCount)
                        .SetProperty(x => x.IssuanceState, issuanceState)
                        .SetProperty(x => x.InvoiceId, invoiceId)
                        .SetProperty(x => x.DueAtUtc, dueAtUtc)
                        .SetProperty(x => x.CommissionCreditApplied,
                            commissionApplied)
                        .SetProperty(x => x.OverpaymentCreditApplied,
                            overpaymentApplied), ct);
                _db.Entry(statement).State = EntityState.Detached;

                if (preCredit < 0)
                {
                    // Negative-statement credit mint (§8.5):
                    // append-only earn, unique per source
                    // statement, same transaction as the claim.
                    _db.CommissionCredits.Add(new CommissionCredit
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantId,
                        Currency = "PKR",
                        Amount = -preCredit,
                        SourceKind = "NegativeStatement",
                        SourceStatementId = statement.Id,
                        CreatedAtUtc = now,
                    });
                }

                _core.StageAudit(tenantId, "commission.statement_issued",
                    "commission-statement", statement.Id.ToString("N"), actorId,
                    $"{kind} statement {periodStartUtc:yyyy-MM-dd} to {periodEndUtc:yyyy-MM-dd}: "
                    + $"gross {CommissionAccrualCore.Money(gross)}, "
                    + $"reversals {CommissionAccrualCore.Money(reversals)}, "
                    + $"manual net {CommissionAccrualCore.Money(manualNet)}, "
                    + $"pre-credit net {CommissionAccrualCore.Money(preCredit)} "
                    + $"({accrualRows.Count} orders, {adjustmentRows.Count} adjustments, "
                    + $"{openExceptionCount} open exceptions)"
                    + (issuance is not null
                        ? $"; commission invoice {issuance.Invoice.Number} "
                            + $"due {issuance.Invoice.DueAtUtc:yyyy-MM-dd}, "
                            + $"commission credit applied "
                            + $"{CommissionAccrualCore.Money(issuance.CommissionApplied)}, "
                            + $"overpayment credit applied "
                            + $"{CommissionAccrualCore.Money(issuance.OverpaymentApplied)}, "
                            + $"amount due at issue "
                            + $"{CommissionAccrualCore.Money(issuance.AmountDue)}"
                        : preCredit < 0
                            ? $"; commission credit earned {CommissionAccrualCore.Money(-preCredit)}"
                            : "; zero net, no invoice"),
                    forceReason ?? "statement generation", now);

                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _db.ChangeTracker.Clear();
                return new ClaimResult(ClaimOutcome.Issued,
                    CommissionStatementCore.ToDto(statement));
            }
            catch (Exception ex) when (CommissionAccrualCore.IsRetryableRace(ex))
            {
                // Concurrent generation won the statement
                // operation-key/period unique (or a claim race):
                // roll back and let the caller re-derive —
                // repeated generation returns the existing
                // statement/outcome, never a second claim (§7.2.6).
                // Busy/locked is distinguished (O4): it proves
                // no winner, and persistent busy must surface as
                // a busy block at retry exhaustion, not as a
                // silent/flag outcome.
                try { await tx.RollbackAsync(ct); }
                finally { _db.ChangeTracker.Clear(); }
                return new ClaimResult(ClaimOutcome.Retry, null,
                    Busy: CommissionAccrualCore.IsBusyRace(ex));
            }
            catch
            {
                try { await tx.RollbackAsync(ct); }
                finally { _db.ChangeTracker.Clear(); }
                throw;
            }
        });
    }

    // ------------------------------------------------------------------
    // Invoice issuance (BILL-07, §8.1/§8.5)
    // ------------------------------------------------------------------

    private sealed record IssuancePlan(
        SubscriptionInvoice Invoice,
        IReadOnlyList<(Guid CreditId, decimal Amount)> CommissionPortions,
        IReadOnlyList<(Guid PaymentId, decimal Amount)> OverpaymentPortions,
        decimal CommissionApplied, decimal OverpaymentApplied, decimal AmountDue);

    /// <summary>Drain pre-BILL-07 PendingIssuance statements,
    /// oldest period first, each exactly once. Runs at the head
    /// of every generate pass (flag on); the concurrent loser
    /// re-reads Issued inside the locks and skips — one invoice,
    /// one credit spend, never a second.</summary>
    internal async Task<int> IssuePendingAsync(
        Guid tenantId, Guid? actorId, CancellationToken ct)
    {
        var pendingIds = await _db.CommissionStatements.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.TenantId == tenantId
                && x.IssuanceState
                    == CommissionStatementIssuanceStates.PendingIssuance)
            .OrderBy(x => x.PeriodStartUtc).ThenBy(x => x.IssuedAtUtc)
            .ThenBy(x => x.Id)
            .Select(x => x.Id).ToListAsync(ct);
        var issued = 0;
        foreach (var statementId in pendingIds)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (await IssueOneAsync(tenantId, statementId, actorId, ct))
                        issued++;
                    break;
                }
                catch (Exception ex)
                    when (CommissionAccrualCore.IsRetryableRace(ex) && attempt < 2)
                {
                    // Unique operation-key / statement-invoice race:
                    // re-read; the winner's Issued state decides.
                    _db.ChangeTracker.Clear();
                }
            }
        }
        return issued;
    }

    private async Task<bool> IssueOneAsync(Guid tenantId, Guid statementId,
        Guid? actorId, CancellationToken ct)
    {
        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var now = UtcNow;
            await using var tx = _db.Database.ProviderName
                    == CommissionAccrualCore.NpgsqlProviderName
                ? await _db.Database.BeginTransactionAsync(
                    IsolationLevel.ReadCommitted, ct)
                : await _db.Database.BeginTransactionAsync(ct);
            try
            {
                await LockGenerationAsync(tenantId, ct);
                var statement = await _db.CommissionStatements
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.Id == statementId
                        && x.TenantId == tenantId, ct);
                if (statement is null || statement.IssuanceState
                        != CommissionStatementIssuanceStates.PendingIssuance)
                {
                    await tx.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    return false;
                }
                var episode = await _db.Subscriptions.IgnoreQueryFilters()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == statement.SubscriptionId, ct)
                    ?? throw new InvalidOperationException(
                        "Commission statement generating episode missing.");
                var plan = await PrepareIssuanceAsync(tenantId, episode,
                    statement.Id, statement.PeriodStartUtc,
                    statement.PeriodEndUtc, statement.PreCreditNetAmount,
                    statement.AccrualCount, now, ct);
                _db.Invoices.Add(plan.Invoice);
                await _db.SaveChangesAsync(ct);
                StageIssuanceCredits(tenantId, statement.Id, plan, actorId, now);
                statement.IssuanceState = CommissionStatementIssuanceStates.Issued;
                statement.InvoiceId = plan.Invoice.Id;
                statement.DueAtUtc = plan.Invoice.DueAtUtc;
                statement.CommissionCreditApplied = plan.CommissionApplied;
                statement.OverpaymentCreditApplied = plan.OverpaymentApplied;
                statement.AmountDueAtIssue = plan.AmountDue;
                _core.StageAudit(tenantId, "commission.invoice_issued",
                    "commission-statement", statement.Id.ToString("N"), actorId,
                    $"commission invoice {plan.Invoice.Number} issued for "
                    + $"statement {statement.PeriodStartUtc:yyyy-MM-dd} to "
                    + $"{statement.PeriodEndUtc:yyyy-MM-dd}: total "
                    + $"{CommissionAccrualCore.Money(plan.Invoice.Total)}, "
                    + $"commission credit applied "
                    + $"{CommissionAccrualCore.Money(plan.CommissionApplied)}, "
                    + $"overpayment credit applied "
                    + $"{CommissionAccrualCore.Money(plan.OverpaymentApplied)}, "
                    + $"amount due at issue "
                    + $"{CommissionAccrualCore.Money(plan.AmountDue)}, due "
                    + $"{plan.Invoice.DueAtUtc:yyyy-MM-dd}",
                    "statement issuance", now);
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                _db.ChangeTracker.Clear();
                return true;
            }
            catch
            {
                try { await tx.RollbackAsync(ct); }
                finally { _db.ChangeTracker.Clear(); }
                throw;
            }
        });
    }

    private async Task LockGenerationAsync(Guid tenantId, CancellationToken ct)
    {
        if (_db.Database.ProviderName != CommissionAccrualCore.NpgsqlProviderName)
            return;
        // Same order as the claim: enablement, then money (§8.5.3).
        var enablementKey = $"subscription:commission-enablement:{tenantId:N}";
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({enablementKey}, 0))", ct);
        var moneyKey = $"subscription:tenant:{tenantId:N}";
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({moneyKey}, 0))", ct);
    }

    /// <summary>Build the commission invoice and compute the FIFO
    /// credit plan (commission credit first, then overpayment
    /// cash credit, §8.5.2). Caller holds the money lock and
    /// saves the invoice before staging applications (FK order).
    /// Due date D6: max(PeriodEnd, IssuedAt) +
    /// max(grace + extension, 7) days from the generating
    /// episode's snapshot, frozen on both rows. Fully covered =
    /// born Paid; no activation leg exists here.</summary>
    private async Task<IssuancePlan> PrepareIssuanceAsync(Guid tenantId,
        TenantSubscription episode, Guid statementId,
        DateTime periodStartUtc, DateTime periodEndUtc, decimal preCredit,
        int accrualCount, DateTime now, CancellationToken ct)
    {
        var remaining = preCredit;

        var commissionPortions = new List<(Guid, decimal)>();
        foreach (var (creditId, available) in await CommissionStatementCore
                     .CommissionCreditSourcesAsync(_db, tenantId, ct))
        {
            if (remaining <= 0) break;
            var take = Math.Min(available, remaining);
            commissionPortions.Add((creditId, take));
            remaining -= take;
        }
        var commissionApplied = commissionPortions.Sum(x => x.Item2);

        var overpaymentPortions = new List<(Guid, decimal)>();
        if (remaining > 0)
        {
            foreach (var (paymentId, available) in
                     await OverpaymentSourcesAsync(tenantId, ct))
            {
                if (remaining <= 0) break;
                var take = Math.Min(available, remaining);
                overpaymentPortions.Add((paymentId, take));
                remaining -= take;
            }
        }
        var overpaymentApplied = overpaymentPortions.Sum(x => x.Item2);
        var applied = commissionApplied + overpaymentApplied;

        var dueAtUtc = (periodEndUtc > now ? periodEndUtc : now)
            .AddDays(Math.Max(episode.GracePeriodDays
                + episode.GraceExtensionDays, 7));
        var invoice = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            SubscriptionId = episode.Id,
            Number = $"DK-{now:yyyyMMdd}-{Guid.NewGuid():N}",
            OperationKey = $"commission-invoice:{statementId:N}",
            Purpose = InvoicePurposes.Commission,
            PeriodStartUtc = periodStartUtc,
            PeriodEndUtc = periodEndUtc,
            Subtotal = preCredit,
            Total = preCredit,
            Paid = applied,
            Currency = "PKR",
            Status = applied >= preCredit
                ? InvoiceStatus.Paid : InvoiceStatus.Issued,
            IssuedAtUtc = now,
            DueAtUtc = dueAtUtc,
        };
        invoice.Lines.Add(new SubscriptionInvoiceLine
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Description = $"Commission {periodStartUtc:yyyy-MM-dd} to "
                + $"{periodEndUtc:yyyy-MM-dd} ({accrualCount} orders)",
            Quantity = 1,
            UnitPrice = preCredit,
            Amount = preCredit,
            LineKind = "Commission",
            CommissionStatementId = statementId,
        });
        return new IssuancePlan(invoice, commissionPortions,
            overpaymentPortions, commissionApplied, overpaymentApplied,
            preCredit - applied);
    }

    private void StageIssuanceCredits(Guid tenantId, Guid statementId,
        IssuancePlan plan, Guid? actorId, DateTime now)
    {
        foreach (var (creditId, amount) in plan.CommissionPortions)
            _db.CommissionCreditApplications.Add(new CommissionCreditApplication
            {
                Id = Guid.NewGuid(), TenantId = tenantId, CreditId = creditId,
                StatementId = statementId, InvoiceId = plan.Invoice.Id,
                MoneyCorrectionId = null, Amount = amount, CreatedAtUtc = now,
            });
        foreach (var (paymentId, amount) in plan.OverpaymentPortions)
            _db.MoneyCorrections.Add(new SubscriptionMoneyCorrection
            {
                Id = Guid.NewGuid(), TenantId = tenantId,
                SubscriptionId = plan.Invoice.SubscriptionId,
                InvoiceId = plan.Invoice.Id, PaymentId = paymentId,
                Kind = MoneyCorrectionKind.CreditApplied, Amount = amount,
                Currency = "PKR", Days = 0,
                Reason = "Overpayment credit applied to commission bill.",
                Before = $"Invoice {plan.Invoice.Number} Paid "
                    + $"{CommissionAccrualCore.Money(plan.Invoice.Paid - plan.OverpaymentApplied)} "
                    + $"of {CommissionAccrualCore.Money(plan.Invoice.Total)}",
                After = $"Invoice {plan.Invoice.Number} Paid "
                    + $"{CommissionAccrualCore.Money(plan.Invoice.Paid)} of "
                    + $"{CommissionAccrualCore.Money(plan.Invoice.Total)}",
                ActorId = actorId, CreatedAtUtc = now,
            });
        if (plan.OverpaymentApplied > 0)
            _core.StageAudit(tenantId, "payment.credit_applied",
                "subscription-invoice", plan.Invoice.Id.ToString("N"), actorId,
                $"Overpayment credit "
                + $"{CommissionAccrualCore.Money(plan.OverpaymentApplied)} "
                + $"applied to commission invoice {plan.Invoice.Number}.",
                "credit applied at issuance", now);
    }

    /// <summary>Overpayment credit sources FIFO with remaining
    /// per source payment — the identical ledger formula to
    /// SubscriptionService.ApplyCreditBalanceAsync (§8.5.2),
    /// including staged (uncommitted) correction rows.</summary>
    private async Task<List<(Guid PaymentId, decimal Available)>>
        OverpaymentSourcesAsync(Guid tenantId, CancellationToken ct)
    {
        var rows = await _db.MoneyCorrections.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Currency == "PKR"
                && x.PaymentId != null)
            .Select(x => new { x.PaymentId, x.Kind, x.Amount, x.CreatedAtUtc })
            .ToListAsync(ct);
        var all = rows.Select(x => (PaymentId: x.PaymentId!.Value, x.Kind,
                x.Amount, x.CreatedAtUtc)).ToList();
        foreach (var staged in _db.ChangeTracker
                     .Entries<SubscriptionMoneyCorrection>()
                     .Where(e => e.State == EntityState.Added
                         && e.Entity.TenantId == tenantId
                         && e.Entity.Currency == "PKR"
                         && e.Entity.PaymentId != null))
            all.Add((staged.Entity.PaymentId!.Value, staged.Entity.Kind,
                staged.Entity.Amount, staged.Entity.CreatedAtUtc));

        // One source per PAYMENT, FIFO by its earliest credit row
        // (twin of SubscriptionService.CreditSourcesAsync): a
        // payment can carry two OverpaymentCredit rows (settlement
        // excess plus a plan-change conversion), and the spent /
        // restored legs are per payment — netting them against
        // each earn row separately double-counts the spend and
        // understates (or, read the other way, misstates) the
        // balance available to this statement.
        var earns = all.Where(x => x.Kind == MoneyCorrectionKind.OverpaymentCredit)
            .GroupBy(x => x.PaymentId)
            .Select(g => (PaymentId: g.Key, Earned: g.Sum(x => x.Amount),
                Earliest: g.Min(x => x.CreatedAtUtc)))
            .OrderBy(x => x.Earliest)
            .ThenBy(x => x.PaymentId.ToString("N"), StringComparer.Ordinal);
        var result = new List<(Guid, decimal)>();
        foreach (var earn in earns)
        {
            var spent = all.Where(x => x.PaymentId == earn.PaymentId
                    && x.Kind is MoneyCorrectionKind.CreditApplied
                        or MoneyCorrectionKind.CreditRefunded
                        or MoneyCorrectionKind.CreditReversed)
                .Sum(x => x.Amount);
            var restored = all.Where(x => x.PaymentId == earn.PaymentId
                    && x.Kind == MoneyCorrectionKind.CreditRestored)
                .Sum(x => x.Amount);
            var available = earn.Earned - spent + restored;
            if (available > 0) result.Add((earn.PaymentId, available));
        }
        return result;
    }

    /// <summary>Atomic claim: PostgreSQL UPDATE … WHERE
    /// StatementId IS NULL … RETURNING, totals from the claimed
    /// set only. SQLite fallback selects the claimable set with
    /// the identical EF predicates inside the transaction, then
    /// stamps exactly that id set with chunked set-based
    /// ExecuteUpdate (BILL-11 capacity: query count bounded
    /// independent of orders per statement on both providers —
    /// never a per-order SaveChanges loop; stamping by selected
    /// ids, not by re-running the predicate, keeps totals and
    /// claimed set identical even if a row lands mid-claim).
    /// Exactly-once on SQLite matches the PG predicate
    /// (BILL-11 alarm-accuracy P2-5): each chunk stamps only
    /// rows still StatementId IS NULL and the affected count
    /// must equal the chunk size — a shortfall means a
    /// concurrent claim (canonical vs final, supplemental vs
    /// canonical: different operation keys, same rows) took
    /// part of the selected set between selection and stamp,
    /// so the claim throws the retryable race, the whole
    /// transaction rolls back (statement, stamps, watermark),
    /// and the caller re-derives to the winner's outcome —
    /// never a second statement double-counting rows the
    /// winner already claimed, on either the accrual or the
    /// adjustment leg.</summary>
    private async Task<(List<(decimal Amount, bool IsTrial)> AccrualRows,
        List<(string Kind, decimal Amount)> Adjustments)> ClaimRowsAsync(
        Guid tenantId, CommissionEnablement interval, Guid statementId,
        DateTime now, DateTime accrualCutoffUtc, DateTime adjustmentCutoffUtc,
        CancellationToken ct)
    {
        if (_db.Database.ProviderName != CommissionAccrualCore.NpgsqlProviderName)
        {
            var accruals = await CommissionStatementCore.ClaimableAccruals(
                    _db, tenantId, interval, accrualCutoffUtc)
                .AsNoTracking()
                .Select(x => new { x.Id, x.CommissionAmount, x.IsTrialAtCompletion })
                .ToListAsync(ct);
            var adjustments = await CommissionStatementCore.ClaimableAdjustments(
                    _db, tenantId, interval, adjustmentCutoffUtc)
                .AsNoTracking()
                .Select(x => new { x.Id, x.Kind, x.Amount })
                .ToListAsync(ct);
            foreach (var chunk in accruals.Select(x => x.Id).Chunk(400))
            {
                var ids = chunk.ToList();
                var stamped = await _db.CommissionAccruals.IgnoreQueryFilters()
                    .Where(x => ids.Contains(x.Id) && x.StatementId == null)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.StatementId, statementId)
                        .SetProperty(x => x.StatementedAtUtc, now), ct);
                if (stamped != ids.Count)
                    throw new CommissionClaimRaceException(
                        $"SQLite accrual claim stamped {stamped} of "
                        + $"{ids.Count} selected rows; a concurrent "
                        + "claim took the rest.");
            }
            foreach (var chunk in adjustments.Select(x => x.Id).Chunk(400))
            {
                var ids = chunk.ToList();
                var stamped = await _db.CommissionAdjustments.IgnoreQueryFilters()
                    .Where(x => ids.Contains(x.Id) && x.StatementId == null)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.StatementId, statementId)
                        .SetProperty(x => x.StatementedAtUtc, now), ct);
                if (stamped != ids.Count)
                    throw new CommissionClaimRaceException(
                        $"SQLite adjustment claim stamped {stamped} of "
                        + $"{ids.Count} selected rows; a concurrent "
                        + "claim took the rest.");
            }
            return (accruals.Select(x => (x.CommissionAmount, x.IsTrialAtCompletion)).ToList(),
                adjustments.Select(x => (x.Kind, x.Amount)).ToList());
        }

        // Open interval: ToUtc leg is DateTime.MaxValue (a typed
        // parameter; a nullable IS NULL leg is untypable, 42P18).
        var intervalTo = interval.ToUtc ?? DateTime.MaxValue;
        var accrualClaimRows = await _db.Database.SqlQuery<AccrualClaimRow>($"""
            UPDATE subscription."SUB_CommissionAccruals"
            SET "StatementId" = {statementId}, "StatementedAtUtc" = {now}
            WHERE "TenantId" = {tenantId} AND "IsShadow" = false
              AND "StatementId" IS NULL AND "Currency" = 'PKR'
              AND "CompletedAtUtc" >= {interval.FromUtc}
              AND "CompletedAtUtc" < {accrualCutoffUtc}
              AND "CompletedAtUtc" < {intervalTo}
            RETURNING "CommissionAmount", "IsTrialAtCompletion"
            """).ToListAsync(ct);
        var accrualAmounts = accrualClaimRows
            .Select(x => (x.CommissionAmount, x.IsTrialAtCompletion)).ToList();

        var adjustmentRows = await _db.Database.SqlQuery<AdjustmentClaimRow>($"""
            UPDATE subscription."SUB_CommissionAdjustments" adj
            SET "StatementId" = {statementId}, "StatementedAtUtc" = {now}
            WHERE adj."TenantId" = {tenantId} AND adj."IsShadow" = false
              AND adj."StatementId" IS NULL AND adj."Currency" = 'PKR'
              AND adj."CreatedAtUtc" < {adjustmentCutoffUtc}
              AND (
                (adj."AccrualId" IS NOT NULL AND EXISTS (
                    SELECT 1 FROM subscription."SUB_CommissionAccruals" a
                    WHERE a."TenantId" = {tenantId} AND a."Id" = adj."AccrualId"
                      AND a."CompletedAtUtc" >= {interval.FromUtc}
                      AND a."CompletedAtUtc" < {intervalTo}))
                OR (adj."AccrualId" IS NULL AND adj."Kind" <> 'RefundReversal'
                    AND ((adj."CreatedAtUtc" >= {interval.FromUtc}
                            AND adj."CreatedAtUtc" < {intervalTo})
                        OR (adj."CreatedAtUtc" >= {intervalTo}
                            AND NOT EXISTS (
                                SELECT 1 FROM subscription."SUB_CommissionEnablements" i
                                WHERE i."TenantId" = {tenantId} AND i."Mode" = 'Live'
                                  AND i."FromUtc" <= adj."CreatedAtUtc"
                                  AND (i."ToUtc" IS NULL OR i."ToUtc" > adj."CreatedAtUtc"))
                            AND NOT EXISTS (
                                SELECT 1 FROM subscription."SUB_CommissionEnablements" i
                                WHERE i."TenantId" = {tenantId} AND i."Mode" = 'Live'
                                  AND i."ToUtc" IS NOT NULL
                                  AND i."FromUtc" > {interval.FromUtc}
                                  AND i."FromUtc" <= adj."CreatedAtUtc"))))
              )
            RETURNING adj."Kind" AS "Kind", adj."Amount" AS "Amount"
            """).ToListAsync(ct);
        return (accrualAmounts,
            adjustmentRows.Select(x => (x.Kind, x.Amount)).ToList());
    }

    private sealed class AdjustmentClaimRow
    {
        public string Kind { get; set; } = null!;
        public decimal Amount { get; set; }
    }

    private sealed class AccrualClaimRow
    {
        public decimal CommissionAmount { get; set; }
        public bool IsTrialAtCompletion { get; set; }
    }

    // ------------------------------------------------------------------
    // Preview (non-claiming)
    // ------------------------------------------------------------------

    internal async Task<CommissionPreviewDto> PreviewAsync(
        Guid tenantId, string mode, CancellationToken ct)
    {
        var now = UtcNow;
        var flagOn = await _core.FlagOnAsync(tenantId, ct);
        var commissionBalance = await CommissionStatementCore
            .CommissionCreditBalanceAsync(_db, tenantId, ct);
        var overpaymentBalance = await CommissionStatementCore
            .OverpaymentCreditBalanceAsync(_db, tenantId, ct);
        var context = await LoadContextAsync(tenantId, ct);

        if (mode == CommissionEnablementModes.Shadow)
        {
            var shadowInterval = context.Intervals
                .Where(x => x.Mode == CommissionEnablementModes.Shadow)
                .OrderByDescending(x => x.ToUtc == null)
                .ThenByDescending(x => x.FromUtc).FirstOrDefault();
            var accruals = await _db.CommissionAccruals.IgnoreQueryFilters()
                .AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.IsShadow
                    && x.StatementId == null)
                .ToListAsync(ct);
            var adjustments = await _db.CommissionAdjustments.IgnoreQueryFilters()
                .AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.IsShadow
                    && x.StatementId == null)
                .ToListAsync(ct);
            var exceptions = await _db.CommissionExceptions.IgnoreQueryFilters()
                .AsNoTracking().CountAsync(x => x.TenantId == tenantId
                    && x.Status == "Open" && x.IsShadow, ct);
            return BuildPreview(tenantId, mode, "Shadow",
                shadowInterval?.FromUtc, shadowInterval?.ToUtc ?? now,
                accruals, adjustments, exceptions,
                commissionBalance, overpaymentBalance,
                pendingFinalState: null, flagOn, applyCreditEstimate: false);
        }

        var candidate = await FindFinalCandidateAsync(tenantId, context, ct);
        if (candidate is not null)
        {
            var interval = candidate.Interval;
            var accruals = await CommissionStatementCore.ClaimableAccruals(
                _db, tenantId, interval, interval.ToUtc!.Value)
                .AsNoTracking().ToListAsync(ct);
            var adjustments = await CommissionStatementCore.ClaimableAdjustments(
                _db, tenantId, interval, now).AsNoTracking().ToListAsync(ct);
            var exceptions = await CommissionStatementCore
                .OpenLiveExceptions(_db, tenantId, interval.ToUtc!.Value)
                .CountAsync(x => x.CompletedAtUtc >= interval.FromUtc, ct);
            var supplemental = candidate.FinalIssued
                || (context.Watermark is { } wm && wm >= interval.ToUtc!.Value);
            var periodStart = supplemental
                ? (context.Watermark is { } w && w > interval.ToUtc!.Value
                    ? w : interval.ToUtc!.Value)
                : (context.Watermark is { } w2 && w2 > interval.FromUtc
                    && w2 < interval.ToUtc!.Value ? w2 : interval.FromUtc);
            var periodEnd = supplemental ? now : interval.ToUtc!.Value;
            var pendingState = !flagOn ? "pending_flag"
                : candidate.HasOpenExceptions && !candidate.FinalIssued
                    && !interval.FinalForceRequested
                    ? "pending_exceptions"
                    : CommissionStatementCore.GeneratingEpisode(
                            context.Episodes, periodStart) is null
                        && CommissionStatementCore.GeneratingEpisode(
                            context.Episodes, now) is null
                        ? "pending_episode" : "pending";
            return BuildPreview(tenantId, mode,
                supplemental
                    ? CommissionStatementKinds.SupplementalFinal
                    : CommissionStatementKinds.Final,
                periodStart, periodEnd, accruals, adjustments, exceptions,
                commissionBalance, overpaymentBalance, pendingState, flagOn,
                applyCreditEstimate: true);
        }

        var slice = NextCanonicalSlice(context, now, dueOnly: false);
        if (slice is null)
        {
            return BuildPreview(tenantId, mode, CommissionStatementKinds.Canonical,
                null, null, Array.Empty<CommissionAccrual>(),
                Array.Empty<CommissionAdjustment>(), 0,
                commissionBalance, overpaymentBalance, null, flagOn,
                applyCreditEstimate: true);
        }
        var sliceAccruals = await CommissionStatementCore.ClaimableAccruals(
            _db, tenantId, slice.Interval, slice.PeriodEndUtc)
            .AsNoTracking().ToListAsync(ct);
        var sliceAdjustments = await CommissionStatementCore.ClaimableAdjustments(
            _db, tenantId, slice.Interval, slice.PeriodEndUtc)
            .AsNoTracking().ToListAsync(ct);
        var sliceExceptions = await CommissionStatementCore
            .OpenLiveExceptions(_db, tenantId, slice.PeriodEndUtc)
            .CountAsync(x => x.CompletedAtUtc >= slice.Interval.FromUtc, ct);
        return BuildPreview(tenantId, mode, CommissionStatementKinds.Canonical,
            slice.PeriodStartUtc, slice.PeriodEndUtc,
            sliceAccruals, sliceAdjustments, sliceExceptions,
            commissionBalance, overpaymentBalance, null, flagOn,
            applyCreditEstimate: true);
    }

    private static CommissionPreviewDto BuildPreview(Guid tenantId, string mode,
        string previewKind, DateTime? periodStartUtc, DateTime? periodEndUtc,
        IReadOnlyList<CommissionAccrual> accruals,
        IReadOnlyList<CommissionAdjustment> adjustments, int openExceptions,
        decimal commissionBalance, decimal overpaymentBalance,
        string? pendingFinalState, bool flagOn, bool applyCreditEstimate)
    {
        var (gross, reversals, manualNet, preCredit) = CommissionStatementCore.Totals(
            accruals.Select(x => x.CommissionAmount),
            adjustments.Select(x => (x.Kind, x.Amount)));
        // BILL-07 FIFO: commission credit first, then overpayment
        // credit; the estimate is the combined applied total.
        var estimatedApplied = applyCreditEstimate && preCredit > 0
            ? Math.Min(commissionBalance + overpaymentBalance, preCredit) : 0m;
        return new CommissionPreviewDto(tenantId, mode, previewKind,
            periodStartUtc, periodEndUtc, "PKR",
            gross, reversals, manualNet, preCredit,
            accruals.Count, adjustments.Count, openExceptions,
            accruals.Sum(x => x.OrderTotal),
            CommissionStatementCore.Bands(accruals),
            commissionBalance, overpaymentBalance,
            estimatedApplied,
            preCredit > 0 ? preCredit - estimatedApplied : 0m,
            pendingFinalState, flagOn);
    }
}
