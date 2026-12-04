using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Subscription.Services;

public sealed partial class SubscriptionService
{
    public async Task<int> ProcessDueAsync(int batchSize, CancellationToken ct = default)
    {
        var limit = Math.Clamp(batchSize, 1, 500);
        var now = UtcNow;
        // Platform/system operation: cross-tenant by design (permission-guarded).
        // The lifecycle worker runs with no tenant context and processes every tenant's due rows.
        var due = await _db.Subscriptions.IgnoreQueryFilters().Where(x =>
                ((x.Status == SubscriptionStatus.Pending || x.Status == SubscriptionStatus.Active || x.Status == SubscriptionStatus.Trialing)
                    && x.CurrentPeriodEndsAtUtc != null && x.CurrentPeriodEndsAtUtc <= now)
                || (x.Status == SubscriptionStatus.PastDue && x.GraceEndsAtUtc != null && x.GraceEndsAtUtc <= now))
            .OrderBy(x => x.CurrentPeriodEndsAtUtc).Take(limit).ToListAsync(ct);
        // Platform/system operation: cross-tenant by design (permission-guarded).
        var overdueInvoices = await _db.Invoices.IgnoreQueryFilters().Where(x => x.Status == InvoiceStatus.Issued && x.DueAtUtc <= now)
            .OrderBy(x => x.DueAtUtc).Take(limit).ToListAsync(ct);
        // Pending-payment expiry (D-037): a submission the operator never reviewed within
        // the configured window expires, freeing its invoice for a fresh submission and
        // releasing its reference — an abandoned submission must not block the invoice
        // forever. The sweep shares this method's batch and transaction so an expiry and
        // the subscription rollover it unblocks commit or roll back together.
        // Platform/system operation: cross-tenant by design (permission-guarded).
        var expiryCutoff = now.AddDays(-Math.Max(1, _options.PendingPaymentExpiryDays));
        var expiredPayments = await _db.Payments.IgnoreQueryFilters().Where(x =>
                x.Status == ManualPaymentStatus.PendingReview && x.SubmittedAtUtc <= expiryCutoff)
            .OrderBy(x => x.SubmittedAtUtc).Take(limit).ToListAsync(ct);
        if (due.Count == 0 && overdueInvoices.Count == 0 && expiredPayments.Count == 0) return 0;

        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        foreach (var payment in expiredPayments)
        {
            payment.Status = ManualPaymentStatus.Expired; payment.ConcurrencyStamp = Guid.NewGuid();
            await AddAuditAsync(payment.TenantId, "payment.expired", "payment", payment.Id,
                "Pending payment was not verified within the review window.", ct);
        }
        foreach (var invoice in overdueInvoices) invoice.Status = InvoiceStatus.Overdue;
        foreach (var row in due)
        {
            if (row.CancelAtUtc is { } cancelAt && cancelAt <= now)
            {
                row.Status = SubscriptionStatus.Cancelled; row.CancelledAtUtc = now; row.ConcurrencyStamp = Guid.NewGuid();
                await AddAuditAsync(row.TenantId, "subscription.cancelled", "subscription", row.Id, row.CancellationReason, ct);
                continue;
            }

            if (row.Status == SubscriptionStatus.PastDue)
            {
                // The grace episode ends here, so the platform extension that lengthened
                // it is consumed (D-041, owner's consume-once decision after the
                // independent review): the counter resets, and a later revival starts
                // from zero — its grant accumulates fresh, it does not inherit these days.
                row.Status = SubscriptionStatus.Expired; row.GraceEndsAtUtc = null; row.GraceExtensionDays = 0;
                row.ConcurrencyStamp = Guid.NewGuid();
                await AddAuditAsync(row.TenantId, "subscription.expired", "subscription", row.Id, "Grace period ended.", ct);
                continue;
            }

            if (row.Status == SubscriptionStatus.Pending)
            {
                row.Status = SubscriptionStatus.Expired; row.ConcurrencyStamp = Guid.NewGuid();
                await AddAuditAsync(row.TenantId, "subscription.expired", "subscription", row.Id, "Initial payment was not verified before expiry.", ct);
                continue;
            }

            var periodStart = row.CurrentPeriodEndsAtUtc!.Value;
            var targetVersionId = row.PendingPlanVersionId ?? row.PlanVersionId;
            var targetCycle = row.PendingBillingCycle ?? row.BillingCycle;
            var version = await _db.PlanVersions.Include(x => x.Plan).FirstOrDefaultAsync(x => x.Id == targetVersionId, ct);
            if (version is null || version.Status != PlanStatus.Published || version.Plan.Status != PlanStatus.Published)
            {
                row.Status = SubscriptionStatus.PastDue;
                // The accumulated platform grace extension (D-041) is part of the grace
                // window wherever it is computed, not just in the renewal path below.
                row.GraceEndsAtUtc = periodStart.AddDays(row.GracePeriodDays + row.GraceExtensionDays);
                row.ConcurrencyStamp = Guid.NewGuid();
                await AddAuditAsync(row.TenantId, "subscription.renewal_blocked", "subscription", row.Id,
                    "Renewal plan is unavailable.", ct);
                continue;
            }

            var changedPlan = row.PendingPlanVersionId.HasValue;
            if (changedPlan)
            {
                row.PlanVersionId = version.Id; row.PlanId = version.PlanId; row.PlanVersionNumber = version.VersionNumber;
                row.PlanNameSnapshot = version.Name; row.BillingCycle = targetCycle; row.AgreedPrice = PriceFor(version, targetCycle);
                row.Currency = version.Currency; row.GracePeriodDays = version.GracePeriodDays;
                row.PendingPlanVersionId = null; row.PendingBillingCycle = null; row.PendingChangeAtUtc = null;
                row.PendingChangeRequestedAtUtc = null;
            }

            var periodEnd = AddCycle(periodStart, row.BillingCycle);
            var operationKey = $"cycle:{row.Id:N}:{periodStart.Ticks}";
            await CreateInvoiceAsync(row, changedPlan ? "PlanChange" : "Renewal", operationKey, periodStart, periodEnd, row.AgreedPrice, ct);
            row.CurrentPeriodStartsAtUtc = periodStart; row.CurrentPeriodEndsAtUtc = periodEnd;
            row.TrialEndsAtUtc = null; row.CancelAtUtc = null; row.ConcurrencyStamp = Guid.NewGuid();
            if (row.AgreedPrice == 0m)
            {
                row.Status = SubscriptionStatus.Active; row.GraceEndsAtUtc = null;
            }
            else
            {
                // The platform-granted extension (D-041) counts toward grace exactly like
                // the plan's own grace days: a subscription whose plan carries no grace
                // still enters PastDue while an extension is on record, and its grace end
                // is the period start plus both.
                var graceDays = row.GracePeriodDays + row.GraceExtensionDays;
                row.Status = graceDays > 0 ? SubscriptionStatus.PastDue : SubscriptionStatus.Expired;
                row.GraceEndsAtUtc = graceDays > 0 ? periodStart.AddDays(graceDays) : null;
            }
            await AddAuditAsync(row.TenantId, changedPlan ? "subscription.plan_changed" : "subscription.renewal_invoice_issued",
                "subscription", row.Id, null, ct);
        }
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return due.Count + overdueInvoices.Count + expiredPayments.Count;
    }
}
