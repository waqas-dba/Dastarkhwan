using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Subscription.Services;

public sealed partial class SubscriptionService
{
    public async Task<int> ProcessDueAsync(int batchSize, CancellationToken ct = default)
    {
        var limit = Math.Clamp(batchSize, 1, 500);
        var now = UtcNow;
        // Platform/system operation: cross-tenant by design (permission-guarded).
        // The lifecycle worker runs with no tenant context and processes every tenant's due rows.
        // Audit B-03: the selection must cover every row IsLifecycleDue
        // accepts — in particular a reached CancelAtUtc on a Suspended (or
        // pre-grace-end PastDue) row, which previously was never selected
        // and sat in limbo forever.
        var due = await _db.Subscriptions.IgnoreQueryFilters().Where(x =>
                ((x.Status == SubscriptionStatus.Pending || x.Status == SubscriptionStatus.Active || x.Status == SubscriptionStatus.Trialing)
                    && x.CurrentPeriodEndsAtUtc != null && x.CurrentPeriodEndsAtUtc <= now)
                || (x.Status == SubscriptionStatus.PastDue && x.GraceEndsAtUtc != null && x.GraceEndsAtUtc <= now)
                || (x.CancelAtUtc != null && x.CancelAtUtc <= now
                    && x.Status != SubscriptionStatus.Cancelled && x.Status != SubscriptionStatus.Expired))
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
        // SLA warning: pending-review payments that will expire within the warning
        // window, so operators can review them before the tenant's payment silently
        // expires and the invoice lapses (B-3). The warning window is the stretch
        // BEFORE expiry — submissions aged (expiry − warning) up to expiry. A set
        // aged past expiry would name only payments Step 1 of this same sweep has
        // already expired, and its "days until expiry" would always read 0 (N-09).
        // Deduplicated by audit entry so the warning is written once per payment,
        // not every sweep.
        // Platform/system operation: cross-tenant by design (permission-guarded).
        var warningWindowStart = now.AddDays(-Math.Max(0,
            Math.Max(1, _options.PendingPaymentExpiryDays) - Math.Max(0, _options.PendingPaymentSlaWarningDays)));
        var slaWarningPayments = await _db.Payments.IgnoreQueryFilters().Where(x =>
                x.Status == ManualPaymentStatus.PendingReview
                && x.SubmittedAtUtc > expiryCutoff
                && x.SubmittedAtUtc <= warningWindowStart)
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
        // MVP-15: trial-ending/expired inbox alerts are sweep work too.
        var hasLifecycleAlerts = await _db.Subscriptions.IgnoreQueryFilters().AnyAsync(x =>
            (x.Status == SubscriptionStatus.Trialing && x.CurrentPeriodEndsAtUtc != null
                && x.CurrentPeriodEndsAtUtc > now && x.CurrentPeriodEndsAtUtc <= reminderCutoff)
            || x.Status == SubscriptionStatus.Expired, ct);
        if (due.Count == 0 && overdueInvoices.Count == 0 && expiredPayments.Count == 0
            && graceEnding.Count == 0 && slaWarningPayments.Count == 0
            && !hasLifecycleAlerts) return 0;

        var pendingAlerts = new List<PendingAlert>();
        // Transition log lines are DEFERRED until after each transaction commits
        // (D-060): a rolled-back unit of work must not leave log lines claiming
        // transitions that never persisted — the same discipline DispatchAlerts
        // follows for alert dispatch.
        var deferredLogs = new List<Action>();
        var processed = 0;

        // Step 1: expire stale pending payments and mark overdue invoices first so
        // any subscription rollovers they unblock commit cleanly before per-row
        // lifecycle processing runs (D-037). The SLA-warning writes ride this same
        // transaction, and the block must run when ONLY warnings are due — a
        // warning-only sweep previously wrote nothing because the block was
        // gated on expiries/overdues existing (N-09).
        if (expiredPayments.Count > 0 || overdueInvoices.Count > 0 || slaWarningPayments.Count > 0)
        {
            // R-25: the transaction must run inside the execution strategy — a bare
            // BeginTransactionAsync outside it throws under a retrying strategy
            // (EnableRetryOnFailure) and can never be replayed as one unit of work.
            // Same wrap as ExecuteWithAdvisoryLockAsync in SubscriptionService.
            var strategy = _db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var prepTx = await _db.Database.BeginTransactionAsync(ct);
                try
                {
                    foreach (var payment in expiredPayments)
                    {
                        payment.Status = ManualPaymentStatus.Expired; payment.ConcurrencyStamp = Guid.NewGuid();
                        await AddAuditAsync(payment.TenantId, "payment.expired", "payment", payment.Id,
                            "Pending payment was not verified within the review window.", ct);
                    }
                    // SLA warning: payments pending review that will expire within the
                    // warning window — write one audit entry per payment so operators can
                    // review before the tenant's payment silently expires (B-3).
                    foreach (var payment in slaWarningPayments)
                    {
                        var alreadyWarned = await _db.AuditLogs.IgnoreQueryFilters().AnyAsync(x =>
                            x.Operation == "payment.sla_warning" && x.EntityType == "payment"
                            && x.EntityId == payment.Id.ToString("N"), ct);
                        if (!alreadyWarned)
                        {
                            var daysPending = (int)(now - payment.SubmittedAtUtc).TotalDays;
                            var daysUntilExpiry = Math.Max(0, Math.Max(1, _options.PendingPaymentExpiryDays) - daysPending);
                            await AddAuditAsync(payment.TenantId, "payment.sla_warning", "payment", payment.Id,
                                $"Pending review for {daysPending} day(s); expires in {daysUntilExpiry} day(s) unless verified.", ct);
                        }
                    }
                    foreach (var invoice in overdueInvoices) invoice.Status = InvoiceStatus.Overdue;
                    await _db.SaveChangesAsync(ct);
                    await prepTx.CommitAsync(ct);
                    processed += expiredPayments.Count + overdueInvoices.Count;
                    if (expiredPayments.Count > 0)
                        _logger?.LogInformation(
                            "Lifecycle sweep expired {ExpiredPaymentCount} pending payment(s) that were not verified within the review window.",
                            expiredPayments.Count);
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    await prepTx.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    _logger?.LogWarning(ex, "Lifecycle sweep hit a concurrency conflict while expiring pending payments or marking overdue invoices; skipping batch prep.");
                }
            });
        }

        // Step 2: process each due subscription in its own transaction so a
        // concurrent edit on one tenant rolls back only that row instead of
        // aborting renewals and alerts for every other tenant in the batch.
        foreach (var candidate in due)
        {
            // R-25: as with the prep block above, the per-row transaction runs
            // inside the execution strategy so a retrying strategy can replay it.
            var strategy = _db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var rowTx = await _db.Database.BeginTransactionAsync(ct);
                try
                {
                    var row = await _db.Subscriptions.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == candidate.Id, ct);
                    if (row is null)
                    {
                        await rowTx.RollbackAsync(ct);
                        return;
                    }
                    // Phase 6 review H1 (2026-12-11): the candidate list was
                    // selected before this row's transaction, and the query
                    // above returns the already-tracked candidate instance
                    // without refreshing it — so re-read the row's current
                    // database state and re-validate the due predicate
                    // before transitioning it. A row suspended, grace-
                    // extended, settled or otherwise moved out of the due
                    // set since selection is skipped untouched: the sweep
                    // must never resurrect a Suspended row through the
                    // renewal branch or expire a grace window that was
                    // extended after selection.
                    await _db.Entry(row).ReloadAsync(ct);
                    if (_db.Entry(row).State == EntityState.Detached || !IsLifecycleDue(row, now))
                    {
                        await rowTx.RollbackAsync(ct);
                        return;
                    }

                    PendingAlert? rowAlert = null;
                    var rowLogs = new List<Action>();

                    if (row.CancelAtUtc is { } cancelAt && cancelAt <= now)
                    {
                        // B5: the cancellation landing voids open invoices for
                        // periods at/after the cancellation date (all of them
                        // for a never-activated Pending episode) — legacy rows
                        // scheduled before cancellation voided at request time
                        // are cleaned up here instead of standing as dues.
                        // Verified plan-change money converts to
                        // held credit before the markers clear
                        // (request-time cancellation twin).
                        if (row.PendingPlanVersionId is not null)
                        {
                            foreach (var bill in await ScopedPlanChangeBillsAsync(row, ct))
                                await ConvertPlanChangeBillToCreditAsync(row, bill,
                                    paymentId: null,
                                    "The subscription was cancelled, so this plan-change bill was withdrawn; "
                                    + "its verified money is held as tenant credit (or refundable).", ct);
                            ClearPendingChangeMarkers(row);
                        }
                        await VoidOpenInvoicesAsync(row,
                            row.Status == SubscriptionStatus.Pending ? null : cancelAt, ct);
                        row.Status = SubscriptionStatus.Cancelled; row.CancelledAtUtc = now; row.ConcurrencyStamp = Guid.NewGuid();
                        var cancelledId = row.Id; var cancelledTenant = row.TenantId;
                        rowLogs.Add(() => _logger?.LogInformation(
                            "Subscription {SubscriptionId} of tenant {TenantId} cancelled by the lifecycle sweep (scheduled cancellation reached).",
                            cancelledId, cancelledTenant));
                        await AddAuditAsync(row.TenantId, "subscription.cancelled", "subscription", row.Id, row.CancellationReason, ct);
                    }
                    else if (row.Status == SubscriptionStatus.PastDue)
                    {
                        // A pending upgrade does not survive expiry:
                        // its verified part-payment becomes held
                        // credit and the markers clear, so renewal
                        // is never deadlocked beside it.
                        await ExpirePendingUpgradeAsync(row,
                            "subscription.plan_change_expired",
                            "Pending upgrade expired because the subscription expired unpaid.", ct);
                        // The grace episode ends here, so the platform extension that lengthened
                        // it is consumed (D-041, owner's consume-once decision after the
                        // independent review): the counter resets, and a later revival starts
                        // from zero — its grant accumulates fresh, it does not inherit these days.
                        row.Status = SubscriptionStatus.Expired; row.GraceEndsAtUtc = null; row.GraceExtensionDays = 0;
                        row.ConcurrencyStamp = Guid.NewGuid();
                        var graceExpiredId = row.Id; var graceExpiredTenant = row.TenantId;
                        rowLogs.Add(() => _logger?.LogInformation(
                            "Subscription {SubscriptionId} of tenant {TenantId} expired by the lifecycle sweep: the grace period ended unpaid.",
                            graceExpiredId, graceExpiredTenant));
                        await AddAuditAsync(row.TenantId, "subscription.expired", "subscription", row.Id, "Grace period ended.", ct);
                    }
                    else if (row.Status == SubscriptionStatus.Pending)
                    {
                        // B5: a never-activated episode expiring unpaid voids
                        // its initial invoice — it is not money due for a
                        // subscription that never started.
                        await VoidOpenInvoicesAsync(row, null, ct);
                        row.Status = SubscriptionStatus.Expired; row.ConcurrencyStamp = Guid.NewGuid();
                        var pendingExpiredId = row.Id; var pendingExpiredTenant = row.TenantId;
                        rowLogs.Add(() => _logger?.LogInformation(
                            "Subscription {SubscriptionId} of tenant {TenantId} expired by the lifecycle sweep: the initial payment was not verified in time.",
                            pendingExpiredId, pendingExpiredTenant));
                        await AddAuditAsync(row.TenantId, "subscription.expired", "subscription", row.Id, "Initial payment was not verified before expiry.", ct);
                    }
                    else
                    {
                        var periodStart = row.CurrentPeriodEndsAtUtc!.Value;
                        // Policy 2027-01-01: a pending UPGRADE that
                        // is still unpaid at renewal EXPIRES — it
                        // never applies at rollover and does not
                        // linger into the new cycle at a stale
                        // prorated price. Its bill is withdrawn
                        // (verified part-payments become account
                        // credit, awaiting-review payments expire)
                        // and renewal proceeds on the current plan;
                        // the owner can request the upgrade again.
                        await ExpirePendingUpgradeAsync(row,
                            "subscription.plan_change_expired",
                            "Pending upgrade expired unpaid at renewal; renewal proceeds on the current plan.", ct);
                        // Honour PendingChangeAtUtc: a downgrade
                        // dated after this period starts does not
                        // apply at this rollover (early downgrade);
                        // it stands for the period its date opens.
                        var changedPlan = row.PendingPlanVersionId.HasValue
                            && row.PendingChangeKind != PendingChangeKinds.Upgrade
                            && (row.PendingChangeAtUtc is null
                                || row.PendingChangeAtUtc.Value <= periodStart);
                        var targetCycle = row.PendingBillingCycle ?? row.BillingCycle;
                        SubscriptionPlanVersion? version = changedPlan
                            ? await _db.PlanVersions.Include(x => x.Plan).FirstOrDefaultAsync(x => x.Id == row.PendingPlanVersionId!.Value, ct)
                            : await NewestPublishedVersionAsync(row.PlanId, ct, allowPausedPlan: true);

                        if (version is null || version.Status != PlanStatus.Published
                            || version.Plan.Status is not (PlanStatus.Published or PlanStatus.Inactive))
                        {
                            row.Status = SubscriptionStatus.PastDue;
                            // The accumulated platform grace extension (D-041) is part of the grace
                            // window wherever it is computed, not just in the renewal path below.
                            row.GraceEndsAtUtc = periodStart.AddDays(row.GracePeriodDays + row.GraceExtensionDays);
                            row.ConcurrencyStamp = Guid.NewGuid();
                            var blockedId = row.Id; var blockedTenant = row.TenantId; var blockedGraceEnds = row.GraceEndsAtUtc;
                            rowLogs.Add(() => _logger?.LogWarning(
                                "Subscription {SubscriptionId} of tenant {TenantId} renewal blocked: no published effective plan version; moved to PastDue with grace until {GraceEndsAtUtc}.",
                                blockedId, blockedTenant, blockedGraceEnds));
                            await AddAuditAsync(row.TenantId, "subscription.renewal_blocked", "subscription", row.Id,
                                "Renewal plan is unavailable.", ct);
                            var blockedInvoice = await LatestOpenInvoiceAsync(row.Id, ct);
                            if (blockedInvoice is not null)
                            {
                                rowAlert = PaymentDueAlert(row, blockedInvoice, now);
                                await StageTenantAlertAsync(rowAlert, blockedInvoice.Id, ct);
                            }
                        }
                        else
                        {
                            string? versionMoveNote = null;
                            var originalVersionId = row.PlanVersionId;
                            // J-08/P2: capture current entitlements BEFORE
                            // any version decision mutates the row; the
                            // loss warning is computed after the decision
                            // against the version that actually applies.
                            var currentEntitlements = await EffectiveEntitlementMapAsync(row, ct);
                            // D-175: a scheduled downgrade applies at
                            // renewal even when usage is over the new
                            // limits — never auto-delete; additions
                            // over the limits are refused afterwards.
                            if (changedPlan)
                            {
                                row.PlanVersionId = version.Id; row.PlanId = version.PlanId; row.PlanVersionNumber = version.VersionNumber;
                                row.PlanNameSnapshot = version.Name; row.BillingCycle = targetCycle; row.AgreedPrice = PriceFor(version, targetCycle);
                                row.Currency = version.Currency; row.GracePeriodDays = version.GracePeriodDays;
                                row.PendingPlanVersionId = null; row.PendingBillingCycle = null; row.PendingChangeAtUtc = null;
                                row.PendingChangeRequestedAtUtc = null; row.PendingChangeKind = null;
                                await SupersedeAgreementForPlanChangeAsync(row, version.Id, version.PlanId, ct);
                            }
                            else if (version.Id != row.PlanVersionId
                                && await PendingDowngradeBlockAsync(row, version.Id, ct) is { } resnapshotBlock)
                            {
                                // ENT same-plan re-snapshot guard: a newer
                                // version of the SAME plan can still cut
                                // entitlements below current usage. Hold
                                // the current version (grandfathered,
                                // audited) instead of stranding usage —
                                // the scheduled-change rule, applied to
                                // re-snapshot. Renewal itself proceeds.
                                _logger?.LogWarning(
                                    "Same-plan re-snapshot for tenant {TenantId} held at renewal: {Block}",
                                    row.TenantId, resnapshotBlock);
                                await AddAuditAsync(row.TenantId, "subscription.plan_change_blocked",
                                    "subscription", row.Id, resnapshotBlock, ct);
                                versionMoveNote = "Plan terms held at the current version: current usage exceeds the newest version.";
                                version = await _db.PlanVersions.Include(x => x.Plan)
                                    .FirstOrDefaultAsync(x => x.Id == row.PlanVersionId, ct) ?? version;
                            }
                            else if (version.Id != row.PlanVersionId)
                            {
                                versionMoveNote = $"Plan terms moved from version {row.PlanVersionNumber} to version {version.VersionNumber} at renewal.";
                                row.PlanVersionId = version.Id; row.PlanId = version.PlanId; row.PlanVersionNumber = version.VersionNumber;
                                row.PlanNameSnapshot = version.Name; row.GracePeriodDays = version.GracePeriodDays;
                            }

                            // Fix cycle 1 (P1-1): renewal price is
                            // resolved on EVERY sweep renewal — ended,
                            // expired, future-dated and FollowCatalogue
                            // agreements reprice to catalogue even when
                            // the plan version does not move (previously
                            // the stored agreed price was invoiced
                            // unconditionally in that case), a held
                            // change reprices against the version that
                            // actually applies, and an in-validity
                            // KeepAgreedPrice agreement (or a legacy
                            // negotiated price) keeps its price.
                            // D-175 precedence: a scheduled plan change
                            // that applies here is priced at its target
                            // SNAPSHOT (set in the changedPlan branch
                            // above) — an agreement negotiated for the
                            // old terms never overrides it, not even a
                            // same-plan downgrade whose agreement still
                            // matches the plan id. RenewAsync pricing
                            // and settlement (AgreedPrice = invoice
                            // total) already worked this way; the sweep
                            // now agrees with them on every path.
                            if (!changedPlan)
                            {
                                var (renewalPrice, renewalCurrency, repriceNote) =
                                    await ResolveRenewalPriceAsync(row, version, ct, originalVersionId);
                                row.AgreedPrice = renewalPrice; row.Currency = renewalCurrency;
                                if (repriceNote is not null)
                                    versionMoveNote = (versionMoveNote is null ? "" : versionMoveNote + " ")
                                        + repriceNote;
                            }

                            // J-08/P2: the loss warning is audited only
                            // when the version move actually applied — a
                            // held scheduled change or held re-snapshot
                            // loses nothing this renewal, so naming a
                            // loss in its audit would be false.
                            var lossWarnings = version.Id != originalVersionId
                                ? EntitlementLossWarnings(currentEntitlements,
                                    (await ReadEntitlementsAsync(version.Id, row.Id, ct))
                                        .ToDictionary(x => x.FeatureKey, StringComparer.Ordinal))
                                : (IReadOnlyList<string>)Array.Empty<string>();

                            // J-08 (H-18): a version move that loses deals /
                            // advanced reports / phone alerts names the loss
                            // in the renewal audit (the scheduling response
                            // warned already for scheduled changes; a same-
                            // plan re-snapshot had no scheduling moment).
                            if (lossWarnings.Count > 0)
                                versionMoveNote = (versionMoveNote is null ? "" : versionMoveNote + " ")
                                    + string.Join(" ", lossWarnings);

                            var periodEnd = AddCycle(periodStart, row.BillingCycle);
                            var operationKey = $"cycle:{row.Id:N}:{periodStart.Ticks}";
                            var invoice = await CreateInvoiceAsync(row, changedPlan ? "PlanChange" : "Renewal", operationKey, periodStart, periodEnd, row.AgreedPrice, ct);
                            row.CurrentPeriodStartsAtUtc = periodStart; row.CurrentPeriodEndsAtUtc = periodEnd;
                            // B5: a future CancelAtUtc survives the rollover —
                            // renewal must not silently revoke a scheduled
                            // cancellation that falls inside the new period.
                            // P1-3: freeze the durable trial end
                            // before clearing the scheduled field;
                            // later renewals never move it.
                            if (row.TrialStartedAtUtc is { } tStart)
                                row.TrialEndedAtUtc = FreezeTrialEnd(
                                    row.TrialEndedAtUtc ?? row.TrialEndsAtUtc,
                                    periodStart, tStart);
                            row.TrialEndsAtUtc = null; row.ConcurrencyStamp = Guid.NewGuid();
                            // Zero price OR a renewal bill already fully
                            // settled by applied overpayment credit
                            // (must-fix 2) rolls over Active, never
                            // PastDue for a bill that owes nothing.
                            if (row.AgreedPrice == 0m || invoice.Paid >= invoice.Total)
                            {
                                row.Status = SubscriptionStatus.Active; row.GraceEndsAtUtc = null;
                            }
                            else
                            {
                                var graceDays = row.GracePeriodDays + row.GraceExtensionDays;
                                row.Status = graceDays > 0 ? SubscriptionStatus.PastDue : SubscriptionStatus.Expired;
                                row.GraceEndsAtUtc = graceDays > 0 ? periodStart.AddDays(graceDays) : null;
                            }
                            if (row.Status == SubscriptionStatus.PastDue && invoice.Paid < invoice.Total)
                            {
                                rowAlert = PaymentDueAlert(row, invoice, now);
                                await StageTenantAlertAsync(rowAlert, invoice.Id, ct);
                            }
                            await AddAuditAsync(row.TenantId, changedPlan ? "subscription.plan_changed" : "subscription.renewal_invoice_issued",
                                "subscription", row.Id, versionMoveNote, ct);
                            var renewedId = row.Id; var renewedTenant = row.TenantId;
                            var renewedStatus = row.Status; var renewedPeriodStart = row.CurrentPeriodStartsAtUtc;
                            var renewedVersion = row.PlanVersionNumber; var movedVersion = changedPlan || versionMoveNote is not null;
                            rowLogs.Add(() => _logger?.LogInformation(
                                "Subscription {SubscriptionId} of tenant {TenantId} renewed by the lifecycle sweep into the period starting {PeriodStartUtc}: status is {SubscriptionStatus}.",
                                renewedId, renewedTenant, renewedPeriodStart, renewedStatus));
                            if (movedVersion)
                                rowLogs.Add(() => _logger?.LogInformation(
                                    "Subscription {SubscriptionId} of tenant {TenantId} moved to plan version {PlanVersionNumber} at renewal (plan change or D-042 re-snapshot).",
                                    renewedId, renewedTenant, renewedVersion));
                        }
                    }

                    await _db.SaveChangesAsync(ct);
                    await rowTx.CommitAsync(ct);
                    // D-101: every branch above transitioned this tenant's
                    // subscription (cancelled, expired, renewal-blocked into
                    // PastDue, or rolled into a new period), so the entitlement
                    // signal fires here — after THIS row's transaction committed,
                    // per affected tenant. A row whose commit fails lands in the
                    // catch blocks below and never signals.
                    NotifyEntitlementChanged(row.TenantId);
                    processed++;
                    if (rowAlert is not null) pendingAlerts.Add(rowAlert);
                    deferredLogs.AddRange(rowLogs);
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    await rowTx.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    _logger?.LogWarning(ex,
                        "Lifecycle sweep skipped subscription {SubscriptionId} of tenant {TenantId} due to a concurrent update; other rows in the batch continue.",
                        candidate.Id, candidate.TenantId);
                }
                catch (DbUpdateException ex)
                {
                    await rowTx.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    _logger?.LogWarning(ex,
                        "Lifecycle sweep skipped subscription {SubscriptionId} of tenant {TenantId} due to a database error; other rows in the batch continue. Investigate the poison row.",
                        candidate.Id, candidate.TenantId);
                }
            });
        }
        foreach (var deferredLog in deferredLogs) deferredLog();

        foreach (var row in graceEnding)
        {
            // Still unpaid means an open invoice is still outstanding; a row whose
            // invoices all settled out of band has nothing to alert on.
            var invoice = await LatestOpenInvoiceAsync(row.Id, ct);
            if (invoice is null) continue;
            var pending = new PendingAlert(
                new SubscriptionAlert(row.TenantId, SubscriptionAlertKind.GraceEnding, row.PlanNameSnapshot,
                    invoice.Number, invoice.Total - invoice.Paid, invoice.Currency,
                    invoice.PeriodStartUtc, invoice.PeriodEndUtc, row.GraceEndsAtUtc!.Value,
                    DaysRemaining(row.GraceEndsAtUtc!.Value, now)),
                GraceEndingAlertOperation, "subscription", $"{row.Id:N}:{row.GraceEndsAtUtc!.Value.Ticks}");
            pendingAlerts.Add(pending);
            // Portal inbox copy (D-044). The episode this alert counts down to is
            // already committed state (an earlier sweep put the row in grace), so
            // the inbox row saves on its own here, after the lifecycle transaction.
            if (await StageTenantAlertAsync(pending, invoice.Id, ct))
                await _db.SaveChangesAsync(ct);
        }
        // MVP-15: trial-ending + expired inbox alerts (deduped per episode).
        var trialEnding = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking().Where(x =>
                x.Status == SubscriptionStatus.Trialing && x.CurrentPeriodEndsAtUtc != null
                && x.CurrentPeriodEndsAtUtc > now && x.CurrentPeriodEndsAtUtc <= reminderCutoff)
            .OrderBy(x => x.CurrentPeriodEndsAtUtc).Take(limit).ToListAsync(ct);
        var stagedLifecycle = false;
        foreach (var row in trialEnding)
            stagedLifecycle |= await StageInboxAlertAsync(row.TenantId,
                SubscriptionAlertKind.TrialEnding, row.PlanNameSnapshot, null, null, 0m,
                row.Currency, row.CurrentPeriodStartsAtUtc, row.CurrentPeriodEndsAtUtc!.Value,
                $"trial-ending:{row.Id:N}:{row.CurrentPeriodEndsAtUtc.Value.Ticks}", ct,
                DaysRemaining(row.CurrentPeriodEndsAtUtc.Value, now));
        var expiredRows = await _db.Subscriptions.IgnoreQueryFilters().AsNoTracking().Where(x =>
                x.Status == SubscriptionStatus.Expired && x.CurrentPeriodEndsAtUtc != null)
            .OrderByDescending(x => x.CurrentPeriodEndsAtUtc).Take(limit).ToListAsync(ct);
        foreach (var row in expiredRows)
            stagedLifecycle |= await StageInboxAlertAsync(row.TenantId,
                SubscriptionAlertKind.SubscriptionExpired, row.PlanNameSnapshot, null, null, 0m,
                row.Currency, row.CurrentPeriodStartsAtUtc, row.CurrentPeriodEndsAtUtc!.Value,
                $"expired:{row.Id:N}:{row.CurrentPeriodEndsAtUtc.Value.Ticks}", ct);
        if (stagedLifecycle) await _db.SaveChangesAsync(ct);
        // Alerts fire only after the lifecycle transaction has committed (D-043):
        // billing never waits on — and never fails because of — an email.
        await DispatchAlertsAsync(pendingAlerts, ct);
        return processed;
    }

    // The due predicate ProcessDueAsync selects candidates by, plus the
    // scheduled-cancellation leg its per-row branch finalises: a period
    // that ended (Pending/Active/Trialing), a grace window that ended
    // (PastDue), or a cancellation date that has been reached on a row
    // that has not already ended. Re-validated on the reloaded row inside
    // the per-row transaction (H1 above) so a concurrent change between
    // selection and processing wins over the sweep.
    private static bool IsLifecycleDue(TenantSubscription row, DateTime now)
        => (row.CancelAtUtc is { } cancelAt && cancelAt <= now
                && row.Status is not (SubscriptionStatus.Cancelled or SubscriptionStatus.Expired))
            || (row.Status is SubscriptionStatus.Pending or SubscriptionStatus.Active or SubscriptionStatus.Trialing
                && row.CurrentPeriodEndsAtUtc is { } periodEnd && periodEnd <= now)
            || (row.Status == SubscriptionStatus.PastDue
                && row.GraceEndsAtUtc is { } graceEnd && graceEnd <= now);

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
        // BILL-07 (§8.4): payment-due/grace alerts are subscription
        // acts; an overdue commission bill is visibility-only and
        // never the invoice a grace alert counts down on.
        return await _db.Invoices.IgnoreQueryFilters()
            .Where(x => x.SubscriptionId == subscriptionId
                && (x.Status == InvoiceStatus.Issued || x.Status == InvoiceStatus.Overdue) && x.Paid < x.Total
                // BILL-08 P1-3: subscription-purpose set membership.
                && InvoicePurposes.SubscriptionPurposes.Contains(x.Purpose))
            .OrderByDescending(x => x.IssuedAtUtc).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Stages the tenant-portal copy of a collected alert (D-044) and reports
    /// whether a row was staged, so the post-commit grace-ending path can save
    /// its own row (the in-transaction payment-due paths ride the lifecycle
    /// save). Dedupe mirrors the D-043 dispatch: the alert counts as already
    /// raised when its alert-sent audit entry exists for the key, OR when an
    /// inbox row already exists for the same alert identity — the invoice for a
    /// payment-due alert; the invoice and the grace end it counts down to for a
    /// grace-ending alert (a grace extension moves the end, which is a new
    /// episode and legitimately a new alert, exactly as the D-043 key treats
    /// it). The inbox check is what keeps repeated sweeps from piling up copies
    /// while no sender is registered — in that state no audit entries are ever
    /// written.
    /// </summary>
    private async Task<bool> StageTenantAlertAsync(PendingAlert pending, Guid invoiceId, CancellationToken ct)
    {
        var alert = pending.Alert;
        // Platform/system operation: cross-tenant by design (the lifecycle sweep
        // runs with no tenant context; the rows belong to whichever tenant the
        // alert concerns).
        var alreadySent = await _db.AuditLogs.IgnoreQueryFilters().AnyAsync(x =>
            x.Operation == pending.Operation && x.EntityType == pending.EntityType
            && x.EntityId == pending.EntityId, ct);
        if (alreadySent) return false;
        var raised = _db.TenantAlerts.IgnoreQueryFilters().Where(x =>
            x.TenantId == alert.TenantId && x.Kind == alert.Kind && x.InvoiceId == invoiceId);
        if (alert.Kind == SubscriptionAlertKind.GraceEnding)
            raised = raised.Where(x => x.GraceEndsAtUtc == alert.GraceEndsAtUtc);
        if (await raised.AnyAsync(ct)) return false;
        _db.TenantAlerts.Add(new TenantAlert
        {
            Id = Guid.NewGuid(), TenantId = alert.TenantId, Kind = alert.Kind, PlanName = alert.PlanName,
            InvoiceId = invoiceId, InvoiceNumber = alert.InvoiceNumber, AmountDue = alert.AmountDue,
            Currency = alert.Currency, PeriodStartUtc = alert.PeriodStartUtc, PeriodEndUtc = alert.PeriodEndUtc,
            GraceEndsAtUtc = alert.GraceEndsAtUtc, DaysRemaining = alert.DaysRemaining, CreatedAtUtc = UtcNow,
            DedupeKey = $"{pending.Operation}:{pending.EntityId}"
        });
        return true;
    }

    /// <summary>An alert the sweep decided on, plus the audit-log key that dedupes it (D-043).</summary>
    private sealed record PendingAlert(SubscriptionAlert Alert, string Operation, string EntityType, string EntityId);
}
