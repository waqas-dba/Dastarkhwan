using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>
/// Shared statement mathematics and claim predicates (BILL-06,
/// BILL-02 §7): canonical slice-pattern boundaries (monthly
/// 30-day; annual 12×30 + 5-day stub per 365-day block, D1),
/// generating-episode selection, owner-interval claim queries,
/// derived pending-final state and credit balances.
///
/// Claim ownership refinement of §7.2's tenant-wide predicate:
/// an accrual is owned by the Live interval containing its
/// completion instant; a refund reversal (or accrual-linked
/// manual adjustment) by its accrual's interval; an unlinked
/// manual adjustment by the Live interval open at its creation,
/// or — created while no Live interval was open — the latest
/// closed Live interval before its creation (supplemental-final
/// ownership). This is what makes the §2.2 rules exact: a
/// recovered accrual never claims onto a later interval's
/// period, a manual adjustment created while Live is open never
/// claims on a supplemental final, and a late reversal created
/// after the close still belongs to that interval's final.
/// Within the owning interval claiming is tenant-wide and
/// cross-episode, late rows landing on the next slice labelled
/// by their original dates, exactly as §7.2 requires.
/// </summary>
internal static class CommissionStatementCore
{
    internal static DateTime NextBoundary(DateTime anchorUtc, string cycle, DateTime afterUtc)
    {
        if (cycle == nameof(BillingCycle.Annual))
        {
            var blockTicks = TimeSpan.FromDays(365).Ticks;
            var diff = afterUtc.Ticks - anchorUtc.Ticks;
            var block = FloorDiv(diff, blockTicks);
            var blockStart = anchorUtc.AddTicks(block * blockTicks);
            for (var slice = 1; slice <= 12; slice++)
            {
                var boundary = blockStart.AddDays(30 * slice);
                if (boundary > afterUtc) return boundary;
            }
            return blockStart.AddDays(365);
        }
        var sliceTicks = TimeSpan.FromDays(30).Ticks;
        var k = FloorDiv(afterUtc.Ticks - anchorUtc.Ticks, sliceTicks) + 1;
        return anchorUtc.AddTicks(k * sliceTicks);
    }

    private static long FloorDiv(long value, long divisor)
    {
        var quotient = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0)) quotient--;
        return quotient;
    }

    /// <summary>Covering episode at an instant (§5.2 capture
    /// rule): latest StartsAtUtc at or before it, not cancelled
    /// at or before it, ties by Id ordinal. This is the accrual
    /// money-truth rule: no covering episode at completion means
    /// the plan leg is absent, never a neighbouring episode's
    /// pinned version.</summary>
    internal static TenantSubscription? CoveringEpisode(
        IReadOnlyList<TenantSubscription> episodes, DateTime atUtc)
        => episodes
            .Where(x => x.StartsAtUtc <= atUtc
                && (x.CancelledAtUtc == null || x.CancelledAtUtc > atUtc))
            .OrderByDescending(x => x.StartsAtUtc)
            .ThenBy(x => x.Id.ToString("N"), StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>Latest episode overall (future-dated included),
    /// ties by Id ordinal. Display previews only (§9.1 #10
    /// "else current pinned", tenant effective rate): when no
    /// episode covers now — just cancelled, successor not yet
    /// started — the preview shows the pinned version that will
    /// govern next, while accrual stays covering-only above.
    /// One rule for platform preview and tenant display
    /// (BILL-08 review P2-2); the display/accrual difference is
    /// deliberate and documented at both call sites.</summary>
    internal static TenantSubscription? LatestEpisode(
        IReadOnlyList<TenantSubscription> episodes)
        => episodes
            .OrderByDescending(x => x.StartsAtUtc)
            .ThenBy(x => x.Id.ToString("N"), StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>Generating episode at an instant (§7.1): covering
    /// episode; in an episode gap the latest episode that
    /// started at or before it, so slices continue and final
    /// debt stays attributable.</summary>
    internal static TenantSubscription? GeneratingEpisode(
        IReadOnlyList<TenantSubscription> episodes, DateTime atUtc)
        => CoveringEpisode(episodes, atUtc) ?? episodes
            .Where(x => x.StartsAtUtc <= atUtc)
            .OrderByDescending(x => x.StartsAtUtc)
            .ThenBy(x => x.Id.ToString("N"), StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>Earliest episode start strictly after an
    /// instant, or null when no episode starts after it. The
    /// advance target when a slice start precedes every
    /// episode (Live opened before the first episode starts,
    /// BILL-10 P1-2): generation and display both key off this
    /// one instant, so the first slice the generator claims is
    /// the first period the tenant is shown.</summary>
    internal static DateTime? FirstEpisodeStartAfter(
        IReadOnlyList<TenantSubscription> episodes, DateTime atUtc)
        => episodes
            .Where(x => x.StartsAtUtc > atUtc)
            .Select(x => x.StartsAtUtc)
            .OrderBy(x => x)
            .Select(x => (DateTime?)x)
            .FirstOrDefault();

    /// <summary>One canonical slice derived from a start instant
    /// and the stored pattern state. PatternAnchorUtc/
    /// PatternCycle are the state to store once this slice is
    /// claimed (the re-anchor event when the slice was truncated
    /// by a successor episode or a billing-cycle switch, else
    /// the effective anchor/cycle after any past-event
    /// re-anchor).</summary>
    internal sealed record CanonicalSlice(
        DateTime PeriodStartUtc, DateTime PeriodEndUtc,
        TenantSubscription GeneratingEpisode,
        DateTime PatternAnchorUtc, string PatternCycle);

    /// <summary>The single canonical-slice derivation (§7.1),
    /// shared by the statement generator and the tenant
    /// current-period read so the period the tenant sees is the
    /// slice generation will claim (BILL-08 review P2-1):
    /// generating episode evaluated at the slice start, stored
    /// anchor/cycle once generation has run else initialized to
    /// the generating episode's start + cycle, generating-
    /// episode-change and billing-cycle-switch re-anchors, and
    /// successor-episode / future cycle-switch truncation of
    /// the slice in progress. Null when no episode has started
    /// at or before the slice start — Live can open against a
    /// future-dated episode (BILL-10 P1-2): the generator
    /// advances its start to FirstEpisodeStartAfter so the
    /// first slice starts at that episode's start (accruals
    /// completed inside the interval before it claim on that
    /// slice as late lines — the claim predicate's lower bound
    /// is the interval FromUtc, never the period start), and
    /// the tenant display reports no current period until an
    /// episode has started. Interval-edge truncation and
    /// due-ness stay with the generator.</summary>
    internal static CanonicalSlice? DeriveCanonicalSlice(
        IReadOnlyList<TenantSubscription> episodes,
        DateTime? storedAnchorUtc, string? storedCycle,
        DateTime startUtc)
    {
        var generating = GeneratingEpisode(episodes, startUtc);
        if (generating is null) return null;

        DateTime anchor;
        string cycle;
        if (storedAnchorUtc is { } storedAnchor
            && storedCycle is { } storedPatternCycle)
        {
            anchor = storedAnchor;
            cycle = storedPatternCycle;
        }
        else
        {
            // Initialized at first Live generation to the
            // generating episode's start + cycle (§7.1).
            anchor = generating.StartsAtUtc;
            cycle = generating.BillingCycle.ToString();
        }

        // Generating-episode change re-anchor: the successor
        // episode's start is the new anchor/pattern.
        if (generating.StartsAtUtc > anchor
            && generating.StartsAtUtc <= startUtc)
        {
            anchor = generating.StartsAtUtc;
            cycle = generating.BillingCycle.ToString();
        }

        DateTime? cycleSwitchEvent = null;
        if (cycle != generating.BillingCycle.ToString())
        {
            // Billing-cycle switch within the generating episode:
            // the event is the CurrentPeriodStartsAtUtc at which
            // the new cycle took effect. A future event truncates
            // the slice in progress; a past event re-anchors
            // from it (switch history itself is not persisted —
            // prompt lifecycle generation catches it in-period).
            var eventAt = generating.CurrentPeriodStartsAtUtc;
            if (eventAt > startUtc) cycleSwitchEvent = eventAt;
            else
            {
                anchor = eventAt > anchor ? eventAt : startUtc;
                cycle = generating.BillingCycle.ToString();
            }
        }

        var end = NextBoundary(anchor, cycle, startUtc);
        DateTime? reanchorAt = null;
        string? reanchorCycle = null;

        var successor = episodes
            .Where(x => x.StartsAtUtc > startUtc)
            .OrderBy(x => x.StartsAtUtc)
            .ThenBy(x => x.Id.ToString("N"), StringComparer.Ordinal)
            .FirstOrDefault();
        if (successor is not null && successor.StartsAtUtc < end)
        {
            end = successor.StartsAtUtc;
            reanchorAt = end;
            reanchorCycle = successor.BillingCycle.ToString();
        }
        if (cycleSwitchEvent is { } switchAt && switchAt < end)
        {
            end = switchAt;
            reanchorAt = end;
            reanchorCycle = generating.BillingCycle.ToString();
        }
        if (end <= startUtc) return null;

        return new CanonicalSlice(startUtc, end, generating,
            reanchorAt ?? anchor, reanchorCycle ?? cycle);
    }

    /// <summary>Accrual claim set for one interval: live,
    /// unstatemented, PKR, completed inside the interval and
    /// before the cutoff (period end canonical, interval close
    /// final). Completion exactly at the cutoff belongs to the
    /// next period/interval. Shadow rows never match.</summary>
    internal static IQueryable<CommissionAccrual> ClaimableAccruals(
        SubscriptionDbContext db, Guid tenantId, CommissionEnablement interval,
        DateTime cutoffUtc)
        => db.CommissionAccruals.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && !x.IsShadow
                && x.StatementId == null && x.Currency == "PKR"
                && x.CompletedAtUtc >= interval.FromUtc
                && x.CompletedAtUtc < cutoffUtc
                && (interval.ToUtc == null || x.CompletedAtUtc < interval.ToUtc));

    /// <summary>Adjustment claim set for one interval by owner
    /// derivation (class doc), created before the cutoff
    /// (period end canonical, generation instant final/
    /// supplemental). Shadow rows never match.</summary>
    internal static IQueryable<CommissionAdjustment> ClaimableAdjustments(
        SubscriptionDbContext db, Guid tenantId, CommissionEnablement interval,
        DateTime cutoffUtc)
        => db.CommissionAdjustments.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && !x.IsShadow
                && x.StatementId == null && x.Currency == "PKR"
                && x.CreatedAtUtc < cutoffUtc
                && (
                    // Accrual-linked (every reversal, linked manual):
                    // owner is the accrual's completion interval.
                    (x.AccrualId != null && db.CommissionAccruals.IgnoreQueryFilters()
                        .Any(a => a.TenantId == tenantId && a.Id == x.AccrualId
                            && a.CompletedAtUtc >= interval.FromUtc
                            && (interval.ToUtc == null
                                || a.CompletedAtUtc < interval.ToUtc)))
                    // Unlinked manual: created inside this interval,
                    // or created in a no-Live-open gap whose latest
                    // closed Live interval before creation is this
                    // one (supplemental-final ownership).
                    || (x.AccrualId == null
                        && x.Kind != CommissionAdjustmentKinds.RefundReversal
                        && ((x.CreatedAtUtc >= interval.FromUtc
                                && (interval.ToUtc == null
                                    || x.CreatedAtUtc < interval.ToUtc))
                            || (interval.ToUtc != null
                                && x.CreatedAtUtc >= interval.ToUtc
                                && !db.CommissionEnablements.IgnoreQueryFilters()
                                    .Any(i => i.TenantId == tenantId
                                        && i.Mode == CommissionEnablementModes.Live
                                        && i.FromUtc <= x.CreatedAtUtc
                                        && (i.ToUtc == null
                                            || i.ToUtc > x.CreatedAtUtc))
                                && !db.CommissionEnablements.IgnoreQueryFilters()
                                    .Any(i => i.TenantId == tenantId
                                        && i.Mode == CommissionEnablementModes.Live
                                        && i.ToUtc != null
                                        && i.FromUtc > interval.FromUtc
                                        && i.FromUtc <= x.CreatedAtUtc))))
                ));

    internal static IQueryable<CommissionException> OpenLiveExceptions(
        SubscriptionDbContext db, Guid tenantId, DateTime completedBeforeUtc)
        => db.CommissionExceptions.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && x.Status == "Open"
                && !x.IsShadow && x.CompletedAtUtc < completedBeforeUtc);

    /// <summary>Derived pending-final count for platform
    /// attention: closed Live intervals with unstatemented
    /// owner rows (accrual by completion, adjustment by owner
    /// derivation — never adjustment CreatedAt alone), plus
    /// intervals whose final is blocked by open exceptions
    /// completed inside them, unforced, with no Final yet.
    /// Stored FinalStatementState is never read here; a late
    /// recovery/reversal/manual row after an issued final makes
    /// the interval count again as supplemental-pending.</summary>
    internal static async Task<int> PendingFinalCountAsync(
        SubscriptionDbContext db, CancellationToken ct)
        => await PendingFinalIntervals(db).CountAsync(ct);

    /// <summary>The pending-final interval set behind
    /// PendingFinalCountAsync, exposed for the BILL-11
    /// reconciliation scan's stale-generation leg (pending finals
    /// whose interval closed over 24h ago). One predicate, two
    /// readers — the scan can never drift from the queue count.
    /// <paramref name="closedBeforeUtc"/> optionally bounds to
    /// intervals closed at or before an instant.</summary>
    internal static IQueryable<CommissionEnablement> PendingFinalIntervals(
        SubscriptionDbContext db, DateTime? closedBeforeUtc = null)
    {
        // BILL-07 P1-2: ONE set-based EXISTS count over closed Live
        // intervals — never a per-interval query loop (attention is a
        // hot platform read and intervals accumulate for the life of
        // the deployment). The correlated predicates are the
        // ClaimableAccruals/ClaimableAdjustments owner derivations
        // verbatim, plus the exception-blocked leg, which counts only
        // while the final is unforced and unissued (P1-1: a forced
        // zero-row final is decided, not pending forever).
        return db.CommissionEnablements.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Mode == CommissionEnablementModes.Live && x.ToUtc != null
                && (closedBeforeUtc == null || x.ToUtc <= closedBeforeUtc)
                && (db.CommissionAccruals.IgnoreQueryFilters().Any(a =>
                        a.TenantId == x.TenantId && !a.IsShadow
                        && a.StatementId == null && a.Currency == "PKR"
                        && a.CompletedAtUtc >= x.FromUtc
                        && a.CompletedAtUtc < x.ToUtc)
                    || db.CommissionAdjustments.IgnoreQueryFilters().Any(adj =>
                        adj.TenantId == x.TenantId && !adj.IsShadow
                        && adj.StatementId == null && adj.Currency == "PKR"
                        && ((adj.AccrualId != null
                                && db.CommissionAccruals.IgnoreQueryFilters().Any(a =>
                                    a.TenantId == x.TenantId && a.Id == adj.AccrualId
                                    && a.CompletedAtUtc >= x.FromUtc
                                    && a.CompletedAtUtc < x.ToUtc))
                            || (adj.AccrualId == null
                                && adj.Kind != CommissionAdjustmentKinds.RefundReversal
                                && ((adj.CreatedAtUtc >= x.FromUtc
                                        && adj.CreatedAtUtc < x.ToUtc)
                                    || (adj.CreatedAtUtc >= x.ToUtc
                                        && !db.CommissionEnablements.IgnoreQueryFilters().Any(i =>
                                            i.TenantId == x.TenantId
                                            && i.Mode == CommissionEnablementModes.Live
                                            && i.FromUtc <= adj.CreatedAtUtc
                                            && (i.ToUtc == null
                                                || i.ToUtc > adj.CreatedAtUtc))
                                        && !db.CommissionEnablements.IgnoreQueryFilters().Any(i =>
                                            i.TenantId == x.TenantId
                                            && i.Mode == CommissionEnablementModes.Live
                                            && i.ToUtc != null
                                            && i.FromUtc > x.FromUtc
                                            && i.FromUtc <= adj.CreatedAtUtc))))))
                    || (!x.FinalForceRequested
                        && db.CommissionExceptions.IgnoreQueryFilters().Any(e =>
                            e.TenantId == x.TenantId && e.Status == "Open"
                            && !e.IsShadow
                            && e.CompletedAtUtc < x.ToUtc
                            && e.CompletedAtUtc >= x.FromUtc)
                        && !db.CommissionStatements.IgnoreQueryFilters().Any(st =>
                            st.SourceEnablementId == x.Id
                            && st.Kind == CommissionStatementKinds.Final))));
    }

    /// <summary>Commission-credit balance (§8.5): Σ earn −
    /// Σ applications in PKR, never negative by construction;
    /// clamped at zero only as a display guard against a ledger
    /// anomaly the reconciliation scan must alarm on.</summary>
    /// <summary>Commission-credit earn sources FIFO (CreatedAt,
    /// Id) with remaining per earn, including staged application
    /// rows. The one FIFO formula for issuance (§8.5.2) and
    /// stranded-credit conversion (§8.5.4); callers hold the
    /// per-tenant money lock.</summary>
    internal static async Task<List<(Guid CreditId, decimal Available)>>
        CommissionCreditSourcesAsync(SubscriptionDbContext db, Guid tenantId,
            CancellationToken ct)
    {
        var earns = await db.CommissionCredits.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Currency == "PKR")
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.Amount }).ToListAsync(ct);
        var spentByCredit = await db.CommissionCreditApplications
            .IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .GroupBy(x => x.CreditId)
            .Select(g => new { CreditId = g.Key, Total = g.Sum(x => x.Amount) })
            .ToDictionaryAsync(x => x.CreditId, x => x.Total, ct);
        foreach (var staged in db.ChangeTracker
                     .Entries<CommissionCreditApplication>()
                     .Where(e => e.State == EntityState.Added
                         && e.Entity.TenantId == tenantId))
            spentByCredit[staged.Entity.CreditId] =
                spentByCredit.GetValueOrDefault(staged.Entity.CreditId)
                + staged.Entity.Amount;
        var result = new List<(Guid, decimal)>();
        foreach (var earn in earns)
        {
            var available = earn.Amount
                - spentByCredit.GetValueOrDefault(earn.Id);
            if (available > 0) result.Add((earn.Id, available));
        }
        return result;
    }

    internal static async Task<decimal> CommissionCreditBalanceAsync(
        SubscriptionDbContext db, Guid tenantId, CancellationToken ct)
    {
        // BILL-11 perf: set-based sums (server-side on PG).
        var serverSide = CommissionMoneyAggregates.ServerSide(db);
        var earned = await CommissionMoneyAggregates.SumAsync(
            db.CommissionCredits.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.Currency == "PKR"),
            x => x.Amount, serverSide, ct);
        var applied = await CommissionMoneyAggregates.SumAsync(
            db.CommissionCreditApplications.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.TenantId == tenantId),
            x => x.Amount, serverSide, ct);
        return Math.Max(0m, earned - applied);
    }

    /// <summary>Overpayment-credit balance: the existing money-
    /// correction ledger formula (per source payment remaining,
    /// clamped per source), replicated read-only for preview.
    /// CommissionCreditRefunded is deliberately not a leg.</summary>
    internal static async Task<decimal> OverpaymentCreditBalanceAsync(
        SubscriptionDbContext db, Guid tenantId, CancellationToken ct)
    {
        var kinds = new[]
        {
            MoneyCorrectionKind.OverpaymentCredit, MoneyCorrectionKind.CreditApplied,
            MoneyCorrectionKind.CreditRefunded, MoneyCorrectionKind.CreditReversed,
            MoneyCorrectionKind.CreditRestored, MoneyCorrectionKind.CreditClawedBack,
        };
        // BILL-11 perf: per-source remaining aggregated
        // server-side on PG (one row per source payment back,
        // clamped per source in memory exactly as before);
        // SQLite groups the identical projection in memory.
        var query = db.MoneyCorrections.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Currency == "PKR"
                && kinds.Contains(x.Kind));
        IEnumerable<decimal> remainings;
        if (CommissionMoneyAggregates.ServerSide(db))
        {
            remainings = await query
                .GroupBy(x => x.PaymentId)
                .Select(g =>
                    g.Sum(x => x.Kind == MoneyCorrectionKind.OverpaymentCredit
                        || x.Kind == MoneyCorrectionKind.CreditRestored
                        ? x.Amount : 0m)
                    - g.Sum(x => x.Kind == MoneyCorrectionKind.CreditApplied
                        || x.Kind == MoneyCorrectionKind.CreditRefunded
                        || x.Kind == MoneyCorrectionKind.CreditReversed
                        ? x.Amount : 0m))
                .ToListAsync(ct);
        }
        else
        {
            var rows = await query
                .Select(x => new { x.PaymentId, x.Kind, x.Amount })
                .ToListAsync(ct);
            remainings = rows.GroupBy(x => x.PaymentId)
                .Select(group => group.Sum(row => row.Kind switch
                {
                    MoneyCorrectionKind.OverpaymentCredit => row.Amount,
                    MoneyCorrectionKind.CreditRestored => row.Amount,
                    MoneyCorrectionKind.CreditApplied => -row.Amount,
                    MoneyCorrectionKind.CreditRefunded => -row.Amount,
                    MoneyCorrectionKind.CreditReversed => -row.Amount,
                    _ => 0m,
                }));
        }
        return remainings.Sum(remaining => Math.Max(0m, remaining));
    }

    internal static CommissionStatementDto ToDto(CommissionStatement x) => new(
        x.Id, x.TenantId, x.SubscriptionId, x.Kind, x.SourceEnablementId,
        x.OperationKey, x.PeriodStartUtc, x.PeriodEndUtc, x.Currency,
        x.GrossCommission, x.ReversalTotal, x.ManualAdjustmentNet,
        x.PreCreditNetAmount, x.CommissionCreditApplied,
        x.OverpaymentCreditApplied, x.CreditEarned, x.AmountDueAtIssue,
        x.AccrualCount, x.AdjustmentCount, x.OpenExceptionCountAtIssue,
        x.Status, x.IssuanceState, x.InvoiceId, x.DueAtUtc,
        x.IssuedAtUtc, x.CreatedBy, null,
        x.TrialGrossCommission, x.NonTrialGrossCommission,
        x.StatementNumber);

    internal static IReadOnlyList<CommissionStatementBandDto> Bands(
        IEnumerable<CommissionAccrual> accruals)
        => accruals
            .GroupBy(x => new { x.BranchId, x.RatePercent, x.RateSource })
            .Select(g => new CommissionStatementBandDto(
                g.Key.BranchId, g.Key.RatePercent, g.Key.RateSource,
                g.Sum(x => x.OrderTotal), g.Count(),
                g.Sum(x => x.CommissionAmount)))
            .OrderBy(x => x.BranchId).ThenBy(x => x.RatePercent)
            .ToList();

    /// <summary>BILL-11 perf: statement-detail bands as a
    /// set-based aggregate over the claimed set (GroupBy
    /// branch × rate × source server-side on PG; identical
    /// grouping over the projection on SQLite) instead of
    /// loading every claimed accrual to group in memory.
    /// <paramref name="ignoreFilters"/> distinguishes the
    /// platform read (explicit tenant predicate behind the
    /// platform guard) from the tenant read (EF tenant filter
    /// intact, own-tenant predicate). Shadow rows never band.</summary>
    internal static async Task<IReadOnlyList<(
        Guid BranchId, decimal RatePercent, string RateSource,
        decimal OrderTotal, int OrderCount, decimal CommissionAmount)>>
        StatementBandsAsync(SubscriptionDbContext db, Guid tenantId,
            Guid statementId, bool ignoreFilters, CancellationToken ct)
    {
        var query = ignoreFilters
            ? db.CommissionAccruals.IgnoreQueryFilters().AsNoTracking()
            : db.CommissionAccruals.AsNoTracking();
        query = query.Where(x => x.TenantId == tenantId
            && x.StatementId == statementId && !x.IsShadow);
        if (CommissionMoneyAggregates.ServerSide(db))
        {
            var rows = await query
                .GroupBy(x => new { x.BranchId, x.RatePercent, x.RateSource })
                .Select(g => new
                {
                    g.Key.BranchId,
                    g.Key.RatePercent,
                    g.Key.RateSource,
                    OrderTotal = g.Sum(x => x.OrderTotal),
                    OrderCount = g.Count(),
                    CommissionAmount = g.Sum(x => x.CommissionAmount),
                })
                .ToListAsync(ct);
            return rows
                .Select(x => (x.BranchId, x.RatePercent, x.RateSource,
                    x.OrderTotal, x.OrderCount, x.CommissionAmount))
                .OrderBy(x => x.BranchId).ThenBy(x => x.RatePercent)
                .ToList();
        }
        var projected = await query
            .Select(x => new
            {
                x.BranchId, x.RatePercent, x.RateSource,
                x.OrderTotal, x.CommissionAmount,
            })
            .ToListAsync(ct);
        return projected
            .GroupBy(x => new { x.BranchId, x.RatePercent, x.RateSource })
            .Select(g => (g.Key.BranchId, g.Key.RatePercent, g.Key.RateSource,
                g.Sum(x => x.OrderTotal), g.Count(),
                g.Sum(x => x.CommissionAmount)))
            .OrderBy(x => x.BranchId).ThenBy(x => x.RatePercent)
            .ToList();
    }

    /// <summary>Totals from a claimed/claimable set: gross =
    /// Σ accrual commission, reversals = Σ RefundReversal,
    /// manual net = ManualDebit − ManualCredit (signed).</summary>
    internal static (decimal Gross, decimal Reversals, decimal ManualNet, decimal PreCredit)
        Totals(IEnumerable<decimal> accrualAmounts,
            IEnumerable<(string Kind, decimal Amount)> adjustments)
    {
        var gross = accrualAmounts.Sum();
        var reversals = 0m;
        var manualNet = 0m;
        foreach (var (kind, amount) in adjustments)
        {
            if (kind == CommissionAdjustmentKinds.RefundReversal) reversals += amount;
            else if (kind == CommissionAdjustmentKinds.ManualDebit) manualNet += amount;
            else if (kind == CommissionAdjustmentKinds.ManualCredit) manualNet -= amount;
        }
        return (gross, reversals, manualNet, gross - reversals + manualNet);
    }
}
