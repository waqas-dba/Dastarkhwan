using CoreKit.Subscription.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

/// <summary>MVP-19 platform attention summary: six count queries, no
/// fetch-all lists. Windows: ending/due within 7 days; ageing pending
/// payments submitted over 3 days ago.</summary>
public sealed partial class SubscriptionService
{
    public async Task<SubscriptionResult<PlatformAttentionDto>> GetPlatformAttentionAsync(
        CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<PlatformAttentionDto>(
                SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        var now = UtcNow;
        var soon = now.AddDays(7);
        var ageingBefore = now.AddDays(-3);
        var pending = await _db.Payments.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.Status == ManualPaymentStatus.PendingReview, ct);
        var ageing = await _db.Payments.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.Status == ManualPaymentStatus.PendingReview
                && x.SubmittedAtUtc <= ageingBefore, ct);
        var overdue = await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue)
                && x.DueAtUtc <= now && x.Paid < x.Total, ct);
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
        return SubscriptionResult<PlatformAttentionDto>.Success(
            new PlatformAttentionDto(pending, ageing, overdue, endingSoon, renewals, suspended));
    }

    /// <summary>MVP-05 platform overview: subscription stock counts by
    /// EFFECTIVE status (the same computation entitlement reads use, so
    /// an unswept period-end already reads PastDue/Expired here) plus
    /// invoiced/collected/outstanding money grouped by currency —
    /// never summed across currencies, no MRR. Money rows are projected
    /// as (currency, amount) pairs and summed server-side in memory:
    /// decimal aggregation is not portable across providers (SQLite
    /// test store), and the trailing-window row count is small at MVP
    /// scale. Definitions live on PlatformOverviewDto.</summary>
    public async Task<SubscriptionResult<PlatformOverviewDto>> GetPlatformOverviewAsync(
        int periodDays = 30, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<PlatformOverviewDto>(
                SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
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

        var invoiced = await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.IssuedAtUtc >= from && x.IssuedAtUtc <= now
                && x.Status != InvoiceStatus.Draft && x.Status != InvoiceStatus.Void)
            .Select(x => new { x.Currency, x.Total })
            .ToListAsync(ct);
        var collected = await _db.Payments.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == ManualPaymentStatus.Approved
                && x.VerifiedAtUtc != null && x.VerifiedAtUtc >= from && x.VerifiedAtUtc <= now)
            .Select(x => new { x.Currency, x.Amount })
            .ToListAsync(ct);
        var outstanding = await _db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .Where(x => (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue)
                && x.Paid < x.Total)
            .Select(x => new { x.Currency, Amount = x.Total - x.Paid })
            .ToListAsync(ct);

        static IReadOnlyList<CurrencyTotalDto> ByCurrency(
            IEnumerable<(string Currency, decimal Amount)> rows) => rows
            .GroupBy(x => x.Currency, StringComparer.OrdinalIgnoreCase)
            .Select(g => new CurrencyTotalDto(g.Key.ToUpperInvariant(), g.Sum(x => x.Amount)))
            .OrderBy(x => x.Currency, StringComparer.Ordinal)
            .ToArray();

        return SubscriptionResult<PlatformOverviewDto>.Success(new PlatformOverviewDto(
            active, paying, trial, pastDue, suspended, pending,
            periodDays, now,
            ByCurrency(invoiced.Select(x => (x.Currency, x.Total))),
            ByCurrency(collected.Select(x => (x.Currency, x.Amount))),
            ByCurrency(outstanding.Select(x => (x.Currency, x.Amount)))));
    }
}
