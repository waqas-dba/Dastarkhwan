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
        // Grace-ending alert candidates (D-043): PastDue rows whose grace window closes
        // inside the reminder lead window. Disjoint from `due` above — those rows'
        // windows have already closed. The candidates are re-derived every sweep; the
        // audit log is the dedupe record, so exactly one alert goes out per episode.
        // Platform/system operation: cross-tenant by design (permission-guarded).
        var reminderCutoff = now.AddDays(Math.Max(0, _options.GraceReminderLeadDays));
        var graceEnding = await _db.Subscriptions.IgnoreQueryFilters().Where(x =>
                x.Status == SubscriptionStatus.PastDue && x.GraceEndsAtUtc != null
                && x.GraceEndsAtUtc > now && x.GraceEndsAtUtc <= reminderCutoff)
            .OrderBy(x => x.GraceEndsAtUtc).Take(limit).ToListAsync(ct);
        if (due.Count == 0 && overdueInvoices.Count == 0 && expiredPayments.Count == 0 && graceEnding.Count == 0) return 0;

        var pendingAlerts = new List<PendingAlert>();
        if (due.Count > 0 || overdueInvoices.Count > 0 || expiredPayments.Count > 0)
        {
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
                var changedPlan = row.PendingPlanVersionId.HasValue;
                var targetCycle = row.PendingBillingCycle ?? row.BillingCycle;
                SubscriptionPlanVersion? version;
                if (changedPlan)
                {
                    version = await _db.PlanVersions.Include(x => x.Plan).FirstOrDefaultAsync(x => x.Id == row.PendingPlanVersionId!.Value, ct);
                }
                else
                {
                    // Renewal terms (Project Owner's rule, D-042): a plain renewal moves the
                    // subscriber to the plan's CURRENT terms — the newest published,
                    // already-effective version of the SAME plan — never the version
                    // originally purchased, so a subscriber does not renew forever at a
                    // superseded price and grace. Nothing changes mid-cycle: published
                    // versions are immutable and the move happens only here, at the period
                    // boundary. Resolution reuses the purchasability semantics of
                    // PublishedVersionAsync (IND-03); a plan with no published effective
                    // version at renewal time falls into the renewal-blocked path below.
                    version = await NewestPublishedVersionAsync(row.PlanId, ct);
                }
                if (version is null || version.Status != PlanStatus.Published || version.Plan.Status != PlanStatus.Published)
                {
                    row.Status = SubscriptionStatus.PastDue;
                    // The accumulated platform grace extension (D-041) is part of the grace
                    // window wherever it is computed, not just in the renewal path below.
                    row.GraceEndsAtUtc = periodStart.AddDays(row.GracePeriodDays + row.GraceExtensionDays);
                    row.ConcurrencyStamp = Guid.NewGuid();
                    await AddAuditAsync(row.TenantId, "subscription.renewal_blocked", "subscription", row.Id,
                        "Renewal plan is unavailable.", ct);
                    // Payment-due alert (D-043): the subscription is PastDue owing money.
                    // When an open invoice already exists (e.g. one issued earlier through
                    // RenewAsync) the alert references it; with no invoice there is nothing
                    // concrete to alert on, so no alert is queued.
                    var blockedInvoice = await LatestOpenInvoiceAsync(row.Id, ct);
                    if (blockedInvoice is not null) pendingAlerts.Add(PaymentDueAlert(row, blockedInvoice, now));
                    continue;
                }

                string? versionMoveNote = null;
                if (changedPlan)
                {
                    row.PlanVersionId = version.Id; row.PlanId = version.PlanId; row.PlanVersionNumber = version.VersionNumber;
                    row.PlanNameSnapshot = version.Name; row.BillingCycle = targetCycle; row.AgreedPrice = PriceFor(version, targetCycle);
                    row.Currency = version.Currency; row.GracePeriodDays = version.GracePeriodDays;
                    row.PendingPlanVersionId = null; row.PendingBillingCycle = null; row.PendingChangeAtUtc = null;
                    row.PendingChangeRequestedAtUtc = null;
                }
                else if (version.Id != row.PlanVersionId)
                {
                    // Same-plan version move (D-042): re-snapshot the terms from the newest
                    // version BEFORE the renewal invoice is priced below, so the invoice
                    // carries the current price and the row takes the version's default
                    // grace period. The billing cycle does not change on a same-plan move.
                    // A custom agreement keeps its negotiated price — and the currency that
                    // price is denominated in — while the version identity and the plan's
                    // default grace move like everyone else's (see IsCustomAgreementAsync).
                    // GraceExtensionDays (D-041) is deliberately untouched: the platform
                    // extension is not a plan term and still applies on top of the new
                    // default grace when the next grace episode begins.
                    var customAgreement = await IsCustomAgreementAsync(row, ct);
                    versionMoveNote = $"Plan terms moved from version {row.PlanVersionNumber} to version {version.VersionNumber} at renewal.";
                    row.PlanVersionId = version.Id; row.PlanId = version.PlanId; row.PlanVersionNumber = version.VersionNumber;
                    row.PlanNameSnapshot = version.Name; row.GracePeriodDays = version.GracePeriodDays;
                    if (!customAgreement) { row.AgreedPrice = PriceFor(version, targetCycle); row.Currency = version.Currency; }
                }

                var periodEnd = AddCycle(periodStart, row.BillingCycle);
                var operationKey = $"cycle:{row.Id:N}:{periodStart.Ticks}";
                var invoice = await CreateInvoiceAsync(row, changedPlan ? "PlanChange" : "Renewal", operationKey, periodStart, periodEnd, row.AgreedPrice, ct);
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
                // Payment-due alert (D-043): a paid renewal that lands in grace owes the
                // invoice just issued (which CreateInvoiceAsync may have returned from an
                // earlier RenewAsync issuance — the dedupe key is the invoice either way).
                // A free renewal settles straight back to Active above and never alerts,
                // and neither does a renewal whose grace is zero (Expired on the spot).
                if (row.Status == SubscriptionStatus.PastDue && invoice.Paid < invoice.Total)
                    pendingAlerts.Add(PaymentDueAlert(row, invoice, now));
                await AddAuditAsync(row.TenantId, changedPlan ? "subscription.plan_changed" : "subscription.renewal_invoice_issued",
                    "subscription", row.Id, versionMoveNote, ct);
            }
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        foreach (var row in graceEnding)
        {
            // Still unpaid means an open invoice is still outstanding; a row whose
            // invoices all settled out of band has nothing to alert on.
            var invoice = await LatestOpenInvoiceAsync(row.Id, ct);
            if (invoice is null) continue;
            pendingAlerts.Add(new PendingAlert(
                new SubscriptionAlert(row.TenantId, SubscriptionAlertKind.GraceEnding, row.PlanNameSnapshot,
                    invoice.Number, invoice.Total - invoice.Paid, invoice.Currency,
                    invoice.PeriodStartUtc, invoice.PeriodEndUtc, row.GraceEndsAtUtc!.Value,
                    DaysRemaining(row.GraceEndsAtUtc!.Value, now)),
                GraceEndingAlertOperation, "subscription", $"{row.Id:N}:{row.GraceEndsAtUtc!.Value.Ticks}"));
        }
        // Alerts fire only after the lifecycle transaction has committed (D-043):
        // billing never waits on — and never fails because of — an email.
        await DispatchAlertsAsync(pendingAlerts, ct);
        return due.Count + overdueInvoices.Count + expiredPayments.Count;
    }

    private static int DaysRemaining(DateTime graceEndsAtUtc, DateTime now)
        => Math.Max(0, (int)Math.Ceiling((graceEndsAtUtc - now).TotalDays));

    private PendingAlert PaymentDueAlert(TenantSubscription row, SubscriptionInvoice invoice, DateTime now)
        => new(new SubscriptionAlert(row.TenantId, SubscriptionAlertKind.PaymentDue, row.PlanNameSnapshot,
                invoice.Number, invoice.Total - invoice.Paid, invoice.Currency,
                invoice.PeriodStartUtc, invoice.PeriodEndUtc, row.GraceEndsAtUtc!.Value,
                DaysRemaining(row.GraceEndsAtUtc!.Value, now)),
            PaymentDueAlertOperation, "invoice", invoice.Id.ToString("N"));

    private async Task<SubscriptionInvoice?> LatestOpenInvoiceAsync(Guid subscriptionId, CancellationToken ct)
    {
        // Platform/system operation: cross-tenant by design (the lifecycle sweep runs
        // with no tenant context and must find the invoice whichever tenant owns it).
        return await _db.Invoices.IgnoreQueryFilters()
            .Where(x => x.SubscriptionId == subscriptionId
                && (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue) && x.Paid < x.Total)
            .OrderByDescending(x => x.IssuedAtUtc).FirstOrDefaultAsync(ct);
    }

    /// <summary>An alert the sweep decided on, plus the audit-log key that dedupes it (D-043).</summary>
    private sealed record PendingAlert(SubscriptionAlert Alert, string Operation, string EntityType, string EntityId);
}
