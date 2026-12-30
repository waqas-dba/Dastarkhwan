using CoreKit.Subscription.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>MVP-19 platform attention summary: set-based count
/// queries, no fetch-all lists. Windows: ending/due within 7
/// days; ageing pending payments submitted over 3 days ago.
/// BILL-11 P1-1 least-privilege shaping (D7 role split):
/// attention and overview are platform.subscriptions.manage
/// only — a commission-only operator must not read subscription
/// aggregates. The commission queue counts (§5.1 open
/// exceptions, §2.2 pending finals) also have their own
/// either-key commission read (GetCommissionQueueCountsAsync,
/// §10.2). BILL-11 P2-1: the commission-derived fields on
/// attention/overview carry their TRUE values for every caller
/// who passes the subscriptions guard — either-key commission
/// reads already sanction these counts (the exceptions list is
/// either-key and settling overdue commission dues is the
/// subscriptions-only role), so zeroing them for
/// subscriptions-only callers was a false zero, not a boundary.
/// Platform-level counts/aggregates only — no tenant rows
/// cross.</summary>
public sealed partial class SubscriptionService
{
    public async Task<SubscriptionResult<PlatformAttentionDto>> GetPlatformAttentionAsync(
        CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<PlatformAttentionDto>(
                SubscriptionPermissionNames.PlatformManage, ct)
            is { } denied) return denied;
        var now = UtcNow;
        var soon = now.AddDays(7);
        var ageingBefore = now.AddDays(-3);
        var pending = await _db.Payments.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.Status == ManualPaymentStatus.PendingReview, ct);
        var ageing = await _db.Payments.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.Status == ManualPaymentStatus.PendingReview
                && x.SubmittedAtUtc <= ageingBefore, ct);
        // Plan/billing Phase 4: the pending queue split by the paid
        // invoice's purpose (BILL-07 §8.4), ageing leg included.
        // Subscription purposes count plan-side; Commission and any
        // unknown purpose count commission-side (fail-closed
        // complement, same as the overdue-dues split below), so the
        // legs always sum to the totals above. Set-based join, no
        // fetch-all.
        var pendingByPurpose = await _db.Payments.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == ManualPaymentStatus.PendingReview)
            .Join(_db.Invoices.IgnoreQueryFilters().AsNoTracking(),
                x => x.InvoiceId, i => i.Id,
                (x, i) => new { i.Purpose, x.SubmittedAtUtc })
            .GroupBy(x => x.Purpose)
            .Select(g => new
            {
                Purpose = g.Key,
                Pending = g.Count(),
                Ageing = g.Count(x => x.SubmittedAtUtc <= ageingBefore),
            }).ToListAsync(ct);
        var pendingPlan = pendingByPurpose
            .Where(x => InvoicePurposes.IsSubscriptionPurpose(x.Purpose)).Sum(x => x.Pending);
        var pendingCommission = pendingByPurpose
            .Where(x => !InvoicePurposes.IsSubscriptionPurpose(x.Purpose)).Sum(x => x.Pending);
        var ageingPlan = pendingByPurpose
            .Where(x => InvoicePurposes.IsSubscriptionPurpose(x.Purpose)).Sum(x => x.Ageing);
        var ageingCommission = pendingByPurpose
            .Where(x => !InvoicePurposes.IsSubscriptionPurpose(x.Purpose)).Sum(x => x.Ageing);
        // BILL-07 (§8.4): subscription dues and commission dues are
        // separate counts, never one unexplained combined number.
        var overdue = await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue)
                && x.DueAtUtc <= now && x.Paid < x.Total
                // BILL-08 P1-3: subscription-purpose set membership;
                // the commission leg below is its complement, so an
                // unknown purpose counts as non-plan money, never
                // as a plan due.
                && InvoicePurposes.SubscriptionPurposes.Contains(x.Purpose), ct);
        // BILL-11 P2-1: true value for every subscriptions-guarded
        // caller — settling overdue commission dues is this role.
        var overdueCommission = await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue)
                && x.DueAtUtc <= now && x.Paid < x.Total
                && !InvoicePurposes.SubscriptionPurposes.Contains(x.Purpose), ct);
        var endingSoon = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => (x.Status == SubscriptionStatus.Trialing
                    && x.CurrentPeriodEndsAtUtc != null
                    && x.CurrentPeriodEndsAtUtc > now && x.CurrentPeriodEndsAtUtc <= soon)
                || (x.Status == SubscriptionStatus.PastDue
                    && x.GraceEndsAtUtc != null
                    && x.GraceEndsAtUtc > now && x.GraceEndsAtUtc <= soon), ct);
        var renewals = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.Status == SubscriptionStatus.Active
                && x.CurrentPeriodEndsAtUtc != null
                && x.CurrentPeriodEndsAtUtc > now && x.CurrentPeriodEndsAtUtc <= soon, ct);
        var suspended = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.Status == SubscriptionStatus.Suspended, ct);
        var (openExceptions, pendingFinals) =
            await CommissionQueueCountsAsync(ct);
        var health = ReconciliationHealth(openExceptions);
        return SubscriptionResult<PlatformAttentionDto>.Success(
            new PlatformAttentionDto(pending, ageing, overdue, endingSoon, renewals, suspended,
                openExceptions, pendingFinals, overdueCommission,
                health.OpenOver24h, health.OldestExceptionAgeHours,
                health.WaitingRefunds, health.OldestWaitingAgeHours,
                health.Issues, health.SweepFailures,
                health.StaleGeneration,
                health.OldestUnstatementedAgeHours, health.ScannedAtUtc,
                health.Truncated, health.MissingUnknown,
                health.MissingDeferred,
                pendingPlan, pendingCommission, ageingPlan, ageingCommission));
    }

    /// <summary>BILL-11 P1-1: the commission queue counts as an
    /// either-key platform commission read (§10.2) — the surface a
    /// commission-only operator uses instead of the
    /// subscriptions-only overview/attention. Same predicates as
    /// the overview/attention count fields (one shared helper), so
    /// the surfaces can never disagree for a both-keys caller.</summary>
    public async Task<SubscriptionResult<CommissionQueueCountsDto>>
        GetCommissionQueueCountsAsync(CancellationToken ct = default)
    {
        if (await GuardPlatformAnyAsync<CommissionQueueCountsDto>(ct,
                SubscriptionPermissionNames.PlatformManage,
                SubscriptionPermissionNames.PlatformCommissionManage)
            is { } denied) return denied;
        var (openExceptions, pendingFinals) =
            await CommissionQueueCountsAsync(ct);
        // BILL-11 health fields from the last scan snapshot (the
        // scan itself never runs on this read); scanned-at null
        // until the worker's first pass publishes.
        var health = ReconciliationHealth(openExceptions);
        return SubscriptionResult<CommissionQueueCountsDto>.Success(
            new CommissionQueueCountsDto(openExceptions, pendingFinals,
                health.OpenOver24h, health.OldestExceptionAgeHours,
                health.WaitingRefunds, health.OldestWaitingAgeHours,
                health.Issues, health.SweepFailures,
                health.StaleGeneration,
                health.OldestUnstatementedAgeHours, health.ScannedAtUtc,
                health.Truncated, health.MissingUnknown,
                health.MissingDeferred));
    }

    /// <summary>BILL-11 health shaping shared by attention and
    /// queue-counts: snapshot values with live consistency —
    /// OpenExceptionsOver24h clamped to the live open count
    /// (exceptions resolved since the scan must not leave the
    /// aged leg above the live leg) and the oldest-age leg
    /// nulled when nothing is currently open. No snapshot yet:
    /// scanned-at null, MissingUnknown true (honest unknown,
    /// not proven zero), truncated false, deferred zero.</summary>
    private (int OpenOver24h, double? OldestExceptionAgeHours,
        int WaitingRefunds, double? OldestWaitingAgeHours, int Issues,
        int SweepFailures, int StaleGeneration,
        double? OldestUnstatementedAgeHours, DateTime? ScannedAtUtc,
        bool Truncated, bool MissingUnknown, int MissingDeferred)
        ReconciliationHealth(int liveOpenExceptions)
    {
        var health = _reconciliation?.Last;
        return (
            Math.Min(health?.OpenExceptionsOver24h ?? 0, liveOpenExceptions),
            liveOpenExceptions == 0
                ? null
                : health?.OldestOpenExceptionAgeHours,
            health?.WaitingRefunds ?? 0,
            health?.OldestWaitingRefundAgeHours,
            health?.ReconciliationIssues ?? 0,
            health?.SweepFailures ?? 0,
            health?.StatementGenerationStaleTenants ?? 0,
            health?.OldestUnstatementedAccrualAgeHours,
            health?.ScannedAtUtc,
            health?.MissingScanTruncated ?? false,
            health?.MissingOrdersUnknown ?? true,
            health?.MissingOrdersDeferred ?? 0);
    }

    /// <summary>The one commission-queue-count derivation
    /// (BILL-04/05/06): open commission exceptions (shadow
    /// included — the queue is platform work either way, §5.1)
    /// and pending final statements by DERIVATION (never stored
    /// FinalStatementState, §2.2): closed Live intervals with
    /// unstatemented owner rows — accrual by completion,
    /// adjustment by owner derivation (reversal accrual
    /// completion / manual episode, not adjustment CreatedAt
    /// alone, so a reversal created after the close counts as
    /// supplemental-pending) — plus finals blocked by open
    /// exceptions with no Final statement yet. Set-based counts,
    /// shared by attention, overview and the queue-counts read.</summary>
    private async Task<(int OpenExceptions, int PendingFinals)>
        CommissionQueueCountsAsync(CancellationToken ct)
    {
        var openExceptions = await _db.CommissionExceptions
            .IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.Status == "Open", ct);
        var pendingFinals = await CommissionStatementCore
            .PendingFinalCountAsync(_db, ct);
        return (openExceptions, pendingFinals);
    }

    /// <summary>MVP-05 platform overview: subscription stock counts by
    /// EFFECTIVE status (the same computation entitlement reads use, so
    /// an unswept period-end already reads PastDue/Expired here) plus
    /// invoiced/collected/outstanding money grouped by currency —
    /// never summed across currencies, no MRR. BILL-11 perf: money
    /// aggregates group by currency (and purpose for collections)
    /// server-side on PostgreSQL; the SQLite test store cannot
    /// aggregate decimal, so it groups the identical (currency,
    /// amount) projection in memory. Definitions live on
    /// PlatformOverviewDto.</summary>
    public async Task<SubscriptionResult<PlatformOverviewDto>> GetPlatformOverviewAsync(
        int periodDays = 30, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<PlatformOverviewDto>(
                SubscriptionPermissionNames.PlatformManage, ct)
            is { } denied) return denied;
        if (periodDays is < 1 or > 366)
            return SubscriptionResult<PlatformOverviewDto>.Fail(
                "subscription.validation", "Period must be between 1 and 366 days.", 400);
        var now = UtcNow;
        var from = now.AddDays(-periodDays);

        // Current episodes only for stock counts: terminal history
        // (Expired/Cancelled) is not stock. Effective status is
        // computed per row so unswept time transitions count correctly.
        var episodes = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status != SubscriptionStatus.Expired
                && x.Status != SubscriptionStatus.Cancelled)
            .ToListAsync(ct);
        int active = 0, paying = 0, trial = 0, pastDue = 0, suspended = 0, pending = 0;
        foreach (var row in episodes)
        {
            var effective = EffectiveStatusOf(row, now);
            switch (effective)
            {
                case SubscriptionStatus.Active: active++; break;
                case SubscriptionStatus.Trialing: trial++; break;
                case SubscriptionStatus.PastDue: pastDue++; break;
                case SubscriptionStatus.Suspended: suspended++; break;
                case SubscriptionStatus.Pending: pending++; break;
            }
            if (effective is SubscriptionStatus.Active or SubscriptionStatus.PastDue
                && row.AgreedPrice > 0)
                paying++;
        }

        // BILL-07 (§8.4): subscription aggregates exclude commission;
        // commission invoiced/outstanding ride their own split fields.
        // BILL-11 perf: grouped aggregates on PG (currency rows
        // back, merged case-insensitively by ByCurrency exactly
        // as the row projection was); SQLite groups the same
        // projection in memory.
        var serverSide = CommissionMoneyAggregates.ServerSide(_db);
        async Task<List<(string Currency, decimal Amount)>> InvoiceTotalsAsync(
            bool subscriptionPurposes, bool outstandingOnly)
        {
            var query = _db.Invoices.IgnoreQueryFilters().AsNoTracking()
                .Where(x => subscriptionPurposes
                    ? InvoicePurposes.SubscriptionPurposes.Contains(x.Purpose)
                    : !InvoicePurposes.SubscriptionPurposes.Contains(x.Purpose));
            query = outstandingOnly
                ? query.Where(x => (x.Status == InvoiceStatus.Issued
                        || x.Status == InvoiceStatus.Overdue)
                    && x.Paid < x.Total)
                : query.Where(x => x.IssuedAtUtc >= from && x.IssuedAtUtc <= now
                    && x.Status != InvoiceStatus.Draft
                    && x.Status != InvoiceStatus.Void);
            if (serverSide)
                return (await query
                    .GroupBy(x => x.Currency)
                    .Select(g => new
                    {
                        Currency = g.Key,
                        Amount = outstandingOnly
                            ? g.Sum(x => x.Total - x.Paid)
                            : g.Sum(x => x.Total),
                    }).ToListAsync(ct))
                    .Select(x => (x.Currency, x.Amount)).ToList();
            var rows = await query
                .Select(x => new
                {
                    x.Currency,
                    Amount = outstandingOnly ? x.Total - x.Paid : x.Total,
                }).ToListAsync(ct);
            return rows.Select(x => (x.Currency, x.Amount)).ToList();
        }
        var invoiced = await InvoiceTotalsAsync(true, false);
        var commissionInvoiced = await InvoiceTotalsAsync(false, false);
        var outstanding = await InvoiceTotalsAsync(true, true);
        var commissionOutstanding = await InvoiceTotalsAsync(false, true);
        // BILL-08: collected splits by the paid invoice's purpose
        // — plan collections and commission collections are never
        // one combined number (§8.4). Non-subscription purposes
        // count commission-side (P1-3 complement). Grouped by
        // (currency, purpose) on PG; purpose split in memory
        // over the grouped rows.
        var windowFrom = from;
        var collectedQuery = _db.Payments.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(p => p.Status == ManualPaymentStatus.Approved
                && p.VerifiedAtUtc != null && p.VerifiedAtUtc >= windowFrom
                && p.VerifiedAtUtc <= now)
            .Join(_db.Invoices.IgnoreQueryFilters().AsNoTracking(),
                p => p.InvoiceId, i => i.Id,
                (p, i) => new { p.Currency, p.Amount, i.Purpose });
        var collectedRows = serverSide
            ? (await collectedQuery
                .GroupBy(x => new { x.Currency, x.Purpose })
                .Select(g => new
                {
                    g.Key.Currency,
                    g.Key.Purpose,
                    Amount = g.Sum(x => x.Amount),
                }).ToListAsync(ct))
                .Select(x => (x.Currency, x.Amount, x.Purpose)).ToList()
            : (await collectedQuery.ToListAsync(ct))
                .Select(x => (x.Currency, x.Amount, x.Purpose)).ToList();
        var collected = collectedRows
            .Where(x => InvoicePurposes.IsSubscriptionPurpose(x.Purpose))
            .Select(x => (x.Currency, x.Amount)).ToList();
        var commissionCollected = collectedRows
            .Where(x => !InvoicePurposes.IsSubscriptionPurpose(x.Purpose))
            .Select(x => (x.Currency, x.Amount)).ToList();

        static IReadOnlyList<CurrencyTotalDto> ByCurrency(
            IEnumerable<(string Currency, decimal Amount)> rows) => rows
            .GroupBy(x => x.Currency, StringComparer.OrdinalIgnoreCase)
            .Select(g => new CurrencyTotalDto(g.Key.ToUpperInvariant(), g.Sum(x => x.Amount)))
            .OrderBy(x => x.Currency, StringComparer.Ordinal)
            .ToArray();

        // BILL-09 P1.5 counts: identical predicates to
        // attention/queue-counts (one shared helper). BILL-11
        // P2-1: true values for every subscriptions-guarded
        // caller (either-key commission reads, §10.2 — the
        // subscriptions key is one of the two); the commission
        // money splits above are unchanged.
        var (openExceptions, pendingFinals) =
            await CommissionQueueCountsAsync(ct);

        return SubscriptionResult<PlatformOverviewDto>.Success(new PlatformOverviewDto(
            active, paying, trial, pastDue, suspended, pending,
            periodDays, now,
            ByCurrency(invoiced),
            ByCurrency(collected),
            ByCurrency(outstanding),
            ByCurrency(commissionInvoiced),
            ByCurrency(commissionOutstanding),
            ByCurrency(commissionCollected),
            openExceptions, pendingFinals));
    }
}
