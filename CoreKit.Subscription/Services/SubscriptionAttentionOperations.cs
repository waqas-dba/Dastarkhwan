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
}
