using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Subscription.Services;

/// <summary>
/// MVP-05 money corrections: the smallest audited correction path for
/// manual subscription payments — void invoice/payment, credit, refund
/// record, paid-period extension. Platform-admin only
/// (platform.subscriptions.manage, re-checked in-layer), reason always
/// required, every correction appends a SUB_MoneyCorrections row with
/// plain before/after facts plus an audit entry, in one transaction.
/// No online payment or bank-rail refund exists (D-149): a refund here
/// records money handed back outside the system.
/// </summary>
public sealed partial class SubscriptionService : ISubscriptionMoneyCorrectionService
{
    private static string CorrectionMoney(decimal amount, string currency) => $"{amount:0.00} {currency}";

    private static string InvoiceFacts(SubscriptionInvoice i)
        => $"Invoice {i.Number}: paid {CorrectionMoney(i.Paid, i.Currency)} of {CorrectionMoney(i.Total, i.Currency)}, status {i.Status}";

    private SubscriptionMoneyCorrection StageCorrection(
        Guid tenantId, Guid? subscriptionId, Guid? invoiceId, Guid? paymentId,
        MoneyCorrectionKind kind, decimal amount, string currency, int days,
        string reason, string before, string after)
    {
        var row = new SubscriptionMoneyCorrection
        {
            Id = Guid.NewGuid(), TenantId = tenantId, SubscriptionId = subscriptionId,
            InvoiceId = invoiceId, PaymentId = paymentId, Kind = kind,
            Amount = amount, Currency = currency, Days = days,
            Reason = CleanReason(reason)!, Before = before, After = after,
            ActorId = ActorId, CreatedAtUtc = UtcNow,
        };
        _db.MoneyCorrections.Add(row);
        return row;
    }

    private static MoneyCorrectionDto ToCorrectionDto(SubscriptionMoneyCorrection r)
        => new(r.Id, r.TenantId, r.InvoiceId, r.PaymentId, r.Kind, r.Amount,
            r.Currency, r.Days, r.Reason, r.Before, r.After, r.ActorId, r.CreatedAtUtc);

    /// <summary>Runs one correction inside the execution strategy +
    /// transaction (the VerifyPaymentAsync discipline), mapping a
    /// concurrency loss to a plain reload-and-retry refusal.
    /// Tracker discipline (must-fix 3): the tracker is cleared at the
    /// start of EVERY attempt and on every failure path. A retrying
    /// execution strategy replays the body after a transient save
    /// failure; without the clear, the replay re-stages a second
    /// correction/audit/payment row and re-applies the body's mutations
    /// on the already-mutated tracked entities (double credit, double
    /// period extension). Likewise a refused correction must leave
    /// nothing staged, or a later save on this scoped context would
    /// commit the refusal. Corrections are top-level operations, so
    /// nothing legitimate is staged before the body runs.</summary>
    private async Task<SubscriptionResult<MoneyCorrectionDto>> RunCorrectionAsync(
        Func<CancellationToken, Task<SubscriptionResult<MoneyCorrectionDto>>> body,
        bool notifyTenant, Guid tenantId, CancellationToken ct)
    {
        var strategy = _db.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            _db.ChangeTracker.Clear();
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            try
            {
                var outcome = await body(ct);
                if (!outcome.IsSuccess)
                {
                    await transaction.RollbackAsync(ct);
                    _db.ChangeTracker.Clear();
                    return outcome;
                }
                await _db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return outcome;
            }
            catch (DbUpdateConcurrencyException)
            {
                await transaction.RollbackAsync(ct);
                _db.ChangeTracker.Clear();
                return Fail<MoneyCorrectionDto>("subscription.concurrency_conflict",
                    "This billing record changed at the same time. Reload and try the correction again.", 409);
            }
            catch
            {
                // Transient failure: the strategy may replay the body.
                // Roll back and drop every staged/mutated entity so the
                // replay starts from persisted state (idempotent).
                try { await transaction.RollbackAsync(ct); } catch { /* already rolled back */ }
                _db.ChangeTracker.Clear();
                throw;
            }
        });
        if (result.IsSuccess && notifyTenant) NotifyEntitlementChanged(tenantId);
        return result;
    }

    // -----------------------------------------------------------------
    // Overpayment credit balance (must-fix 2). The correction ledger IS
    // the balance: per source (overpaying) payment,
    //   remaining = OverpaymentCredit - CreditApplied - CreditRefunded
    //             - CreditReversed + CreditRestored   (clamped at 0)
    // CreditClawedBack is balance-neutral (the application already
    // spent it; clawback only takes it off the later invoice).
    // The balance applies automatically to the next invoice issued for
    // the tenant in the same currency (CreateInvoiceAsync), is
    // refundable excess-first (RecordRefundAsync), and is reversed /
    // clawed back when its source payment is voided (VoidPaymentAsync).
    // -----------------------------------------------------------------

    private static readonly MoneyCorrectionKind[] CreditBalanceKinds =
    {
        MoneyCorrectionKind.OverpaymentCredit, MoneyCorrectionKind.CreditApplied,
        MoneyCorrectionKind.CreditRefunded, MoneyCorrectionKind.CreditReversed,
        MoneyCorrectionKind.CreditRestored, MoneyCorrectionKind.CreditClawedBack,
    };

    /// <summary>Serializes credit-balance spends for one tenant inside
    /// the caller's transaction (same advisory key as payment
    /// submission, BILL-02 §8.5.3), so two concurrent invoice
    /// creations / corrections / commission issuances cannot spend
    /// the same balance twice. BILL-07: on PostgreSQL a missing
    /// ambient transaction is a programming error and fails closed
    /// — an unlocked credit spend is never silently allowed (the
    /// former no-op). Off PostgreSQL (SQLite harness, sequential)
    /// it is a no-op; operation-key uniqueness still arbitrates
    /// same-bill races there. Re-acquiring inside one transaction
    /// is harmless.</summary>
    private async Task LockCreditBalanceAsync(Guid tenantId, CancellationToken ct)
    {
        if (_db.Database.ProviderName != NpgsqlProviderName) return;
        if (_db.Database.CurrentTransaction is null)
            throw new InvalidOperationException(
                "Credit-balance mutation requires an ambient transaction "
                + "so the per-tenant money lock can be held (BILL-02 §8.5.3).");
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({$"subscription:tenant:{tenantId:N}"}, 0))", ct);
    }

    /// <summary>All credit-balance ledger rows for a tenant+currency,
    /// persisted plus staged-in-this-transaction (so two invoices
    /// created in one unit of work cannot spend the same balance).</summary>
    private async Task<List<SubscriptionMoneyCorrection>> CreditLedgerAsync(
        Guid tenantId, string currency, CancellationToken ct)
    {
        var rows = await _db.MoneyCorrections.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Currency == currency
                && CreditBalanceKinds.Contains(x.Kind))
            .ToListAsync(ct);
        var persisted = rows.Select(x => x.Id).ToHashSet();
        rows.AddRange(_db.ChangeTracker.Entries<SubscriptionMoneyCorrection>()
            .Where(e => e.State == EntityState.Added
                && e.Entity.TenantId == tenantId && e.Entity.Currency == currency
                && CreditBalanceKinds.Contains(e.Entity.Kind)
                && !persisted.Contains(e.Entity.Id))
            .Select(e => e.Entity));
        return rows;
    }

    private static decimal CreditRemainingFor(
        IEnumerable<SubscriptionMoneyCorrection> ledger, Guid sourcePaymentId)
    {
        var remaining = 0m;
        foreach (var row in ledger.Where(x => x.PaymentId == sourcePaymentId))
            remaining += row.Kind switch
            {
                MoneyCorrectionKind.OverpaymentCredit => row.Amount,
                MoneyCorrectionKind.CreditRestored => row.Amount,
                MoneyCorrectionKind.CreditApplied => -row.Amount,
                MoneyCorrectionKind.CreditRefunded => -row.Amount,
                MoneyCorrectionKind.CreditReversed => -row.Amount,
                _ => 0m, // CreditClawedBack: balance-neutral
            };
        return Math.Max(0m, remaining);
    }

    /// <summary>Unspent credit sources, oldest first (FIFO spend).</summary>
    private async Task<List<(Guid SourcePaymentId, decimal Remaining)>> CreditSourcesAsync(
        Guid tenantId, string currency, CancellationToken ct)
    {
        var ledger = await CreditLedgerAsync(tenantId, currency, ct);
        // One source per PAYMENT, FIFO by its earliest credit row:
        // a payment can carry two OverpaymentCredit rows (settlement
        // excess plus a plan-change conversion of its allocated
        // part), and CreditRemainingFor already totals every row
        // for the payment — listing it once per row would spend
        // the same balance twice.
        return ledger
            .Where(x => x.Kind == MoneyCorrectionKind.OverpaymentCredit && x.PaymentId is not null)
            .GroupBy(x => x.PaymentId!.Value)
            .Select(g => (SourcePaymentId: g.Key,
                Remaining: CreditRemainingFor(ledger, g.Key),
                Earliest: g.Min(x => x.CreatedAtUtc),
                FirstId: g.OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id).First().Id))
            .Where(x => x.Remaining > 0m)
            .OrderBy(x => x.Earliest).ThenBy(x => x.FirstId)
            .Select(x => (x.SourcePaymentId, x.Remaining))
            .ToList();
    }

    /// <summary>Applies the tenant's unspent overpayment credit to a
    /// just-created invoice (caller saves). Sets Paid/Status and stages
    /// one CreditApplied row per source portion. Returns the amount
    /// applied. Same-currency only: credit never converts currency.
    /// CROSS-PURPOSE BY DESIGN (plan/billing Phase 4, preserved —
    /// no policy change): the balance is the tenant's money held by
    /// the platform, not purpose-tagged funds, so excess from a
    /// commission bill settles the next plan bill and excess from a
    /// plan bill settles the next commission bill, FIFO by source
    /// payment. Purpose separation (BILL-07) governs what settlement
    /// may MUTATE (a commission bill never activates the shop) and
    /// how counts/aggregates are reported — never whose money the
    /// credit is. The source payment id rides every CreditApplied
    /// row, so the crossing stays fully traceable and refundable
    /// excess-first. Pinned by PlanBillingPhase4Tests.</summary>
    private async Task<decimal> ApplyCreditBalanceAsync(
        SubscriptionInvoice invoice, CancellationToken ct)
    {
        if (invoice.Total <= 0m || invoice.Paid >= invoice.Total) return 0m;
        await LockCreditBalanceAsync(invoice.TenantId, ct);
        var sources = await CreditSourcesAsync(invoice.TenantId, invoice.Currency, ct);
        var appliedTotal = 0m;
        foreach (var (sourcePaymentId, remaining) in sources)
        {
            var outstanding = invoice.Total - invoice.Paid;
            if (outstanding <= 0m) break;
            var portion = Math.Min(remaining, outstanding);
            var before = InvoiceFacts(invoice);
            invoice.Paid += portion;
            invoice.Status = invoice.Paid >= invoice.Total
                ? InvoiceStatus.Paid : InvoiceStatus.Issued;
            invoice.ConcurrencyStamp = Guid.NewGuid();
            StageCorrection(invoice.TenantId, invoice.SubscriptionId, invoice.Id, sourcePaymentId,
                MoneyCorrectionKind.CreditApplied, portion, invoice.Currency, 0,
                "Extra from an earlier overpayment applied to this bill.",
                before,
                InvoiceFacts(invoice)
                    + $"; {CorrectionMoney(portion, invoice.Currency)} of earlier overpayment credit used");
            appliedTotal += portion;
        }
        if (appliedTotal > 0m)
            await AddAuditAsync(invoice.TenantId, "payment.credit_applied", "invoice", invoice.Id,
                $"{CorrectionMoney(appliedTotal, invoice.Currency)} of overpayment credit applied to this bill.", ct);
        return appliedTotal;
    }

    /// <summary>Net applied overpayment credit standing on an invoice
    /// (applied - clawed back - restored), across all sources.</summary>
    private async Task<decimal> AppliedCreditNetAsync(
        SubscriptionInvoice invoice, CancellationToken ct)
    {
        var ledger = await CreditLedgerAsync(invoice.TenantId, invoice.Currency, ct);
        return Math.Max(0m, ledger
            .Where(x => x.InvoiceId == invoice.Id)
            .Sum(x => x.Kind switch
            {
                MoneyCorrectionKind.CreditApplied => x.Amount,
                MoneyCorrectionKind.CreditClawedBack => -x.Amount,
                MoneyCorrectionKind.CreditRestored => -x.Amount,
                _ => 0m,
            }));
    }

    /// <summary>Returns applied credit on an invoice being voided to
    /// the balance (caller saves, invoice status set by caller).
    /// Restores only applied-minus-clawed-minus-already-restored per
    /// source, and takes it off the invoice's Paid.</summary>
    private async Task<decimal> RestoreAppliedCreditAsync(
        SubscriptionInvoice invoice, string reason, CancellationToken ct)
    {
        await LockCreditBalanceAsync(invoice.TenantId, ct);
        var ledger = await CreditLedgerAsync(invoice.TenantId, invoice.Currency, ct);
        var restoredTotal = 0m;
        foreach (var group in ledger
            .Where(x => x.InvoiceId == invoice.Id && x.PaymentId is not null)
            .GroupBy(x => x.PaymentId!.Value))
        {
            var net = group.Sum(x => x.Kind switch
            {
                MoneyCorrectionKind.CreditApplied => x.Amount,
                MoneyCorrectionKind.CreditClawedBack => -x.Amount,
                MoneyCorrectionKind.CreditRestored => -x.Amount,
                _ => 0m,
            });
            if (net <= 0m) continue;
            var portion = Math.Min(net, invoice.Paid);
            if (portion <= 0m) continue;
            var before = InvoiceFacts(invoice);
            invoice.Paid -= portion;
            StageCorrection(invoice.TenantId, invoice.SubscriptionId, invoice.Id, group.Key,
                MoneyCorrectionKind.CreditRestored, portion, invoice.Currency, 0,
                reason, before,
                InvoiceFacts(invoice)
                    + $"; {CorrectionMoney(portion, invoice.Currency)} overpayment credit returned to the balance");
            restoredTotal += portion;
        }
        if (restoredTotal > 0m)
            await AddAuditAsync(invoice.TenantId, "payment.credit_restored", "invoice", invoice.Id,
                $"{CorrectionMoney(restoredTotal, invoice.Currency)} of applied credit returned to the balance.", ct);
        return restoredTotal;
    }

    /// <summary>Activates a subscription whose invoice was fully
    /// settled by applied overpayment credit at issuance — the
    /// settlement outcome (plan-change timing, period move, grace
    /// consume-once, alerts) without a payment row, mirroring
    /// SettleApprovedPaymentAsync's full-settlement leg. Caller saves
    /// and notifies. Returns false when the invoice is not fully
    /// settled, is stale, already activated for this period, or the
    /// subscription is suspended/cancelled (credit stays applied;
    /// reactivation is the operator's separate act).</summary>
    private async Task<bool> ActivateForCreditSettledInvoiceAsync(
        TenantSubscription subscription, SubscriptionInvoice invoice, CancellationToken ct)
    {
        // BILL-07 purpose contract (§8.2): the credit-activation twin
        // is inside the contract — a commission invoice born Paid by
        // applied credit activates nothing, ever. Only subscription
        // purposes may move status/period/trial/grace/pending change/
        // agreed price/plan version here.
        if (!InvoicePurposes.IsSubscriptionPurpose(invoice.Purpose)) return false;
        if (invoice.Total <= 0m || invoice.Paid < invoice.Total) return false;
        if (subscription.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.Suspended)
            return false;
        // D-175 upgrade bill settled by held credit: apply the
        // upgrade, preserve the period (its invoice period IS the
        // current period, which the generic guards below would
        // otherwise refuse as already-active). Scoped to bills
        // issued for THIS request (P1-1 family): an older
        // PlanChange bill settled by credit never applies or
        // converts a later pending upgrade. P1-2: a converted
        // outcome is handled here too — generic activation must
        // not run over the voided bill.
        if (invoice.Purpose == "PlanChange"
            && subscription.PendingChangeKind == PendingChangeKinds.Upgrade
            && (subscription.PendingChangeRequestedAtUtc is not { } upgradeRequestedAt
                || invoice.IssuedAtUtc >= upgradeRequestedAt))
        {
            var outcome = await ApplyPendingUpgradeAsync(
                subscription, invoice, paymentId: null, ct);
            if (outcome != PendingUpgradeOutcome.NotPending)
            {
                subscription.ConcurrencyStamp = Guid.NewGuid();
                await ResolveAlertsForInvoiceAsync(invoice.Id, ct);
                if (outcome == PendingUpgradeOutcome.Applied)
                    await AddAuditAsync(subscription.TenantId, "invoice.settled", "invoice", invoice.Id,
                        "Upgrade bill settled by held credit; upgrade took effect.", ct);
                return true;
            }
        }
        // Early-settled future period: bill stands Paid, plan
        // change/entitlements/period wait for that period
        // (settlement twin).
        if (invoice.PeriodStartUtc > UtcNow
            && subscription.PendingPlanVersionId is not null
            && subscription.PendingChangeKind != PendingChangeKinds.Upgrade
            && subscription.PendingChangeAtUtc is { } futureChangeAt
            && invoice.PeriodStartUtc >= futureChangeAt) return false;
        if (invoice.PeriodEndUtc <= subscription.CurrentPeriodStartsAtUtc) return false;
        // Credit settling a renewal that advances the period
        // expires a pending upgrade first (settlement twin).
        var upgradeBillEnd = subscription.PendingChangeKind == PendingChangeKinds.Upgrade
            ? (await ScopedPlanChangeBillsAsync(subscription, ct))
                .Select(x => (DateTime?)x.PeriodEndUtc).Max()
            : null;
        if (subscription.PendingChangeKind == PendingChangeKinds.Upgrade
            && upgradeBillEnd is { } billEnd
            && invoice.PeriodStartUtc >= billEnd)
            await ExpirePendingUpgradeAsync(subscription,
                "subscription.plan_change_expired",
                "Pending upgrade expired because the renewal bill was settled by credit and the period advanced; "
                + "request the upgrade again on the new period if still wanted.", ct);
        if (subscription.Status == SubscriptionStatus.Active
            && subscription.CurrentPeriodStartsAtUtc == invoice.PeriodStartUtc
            && subscription.CurrentPeriodEndsAtUtc == invoice.PeriodEndUtc) return false;
        var hadPendingChange = subscription.PendingPlanVersionId is not null;
        if (subscription.PendingPlanVersionId is { } pendingId
            && subscription.PendingChangeAtUtc is { } changeAt && invoice.PeriodStartUtc >= changeAt
            && (subscription.PendingChangeRequestedAtUtc is not { } requestedAt || invoice.IssuedAtUtc >= requestedAt))
        {
            var pending = await _db.PlanVersions.Include(x => x.Plan)
                .FirstOrDefaultAsync(x => x.Id == pendingId, ct);
            // D-175: scheduled downgrade applies even over-limit.
            if (pending is not null && pending.Status == PlanStatus.Published
                && pending.Plan.Status is PlanStatus.Published or PlanStatus.Inactive)
            {
                subscription.PlanVersionId = pending.Id; subscription.PlanId = pending.PlanId;
                subscription.PlanVersionNumber = pending.VersionNumber; subscription.PlanNameSnapshot = pending.Name;
                subscription.BillingCycle = subscription.PendingBillingCycle ?? subscription.BillingCycle;
                subscription.AgreedPrice = invoice.Total; subscription.Currency = pending.Currency;
                subscription.GracePeriodDays = pending.GracePeriodDays;
                subscription.PendingPlanVersionId = null; subscription.PendingBillingCycle = null;
                subscription.PendingChangeAtUtc = null; subscription.PendingChangeRequestedAtUtc = null; subscription.PendingChangeKind = null;
                await SupersedeAgreementForPlanChangeAsync(subscription, pending.Id, pending.PlanId, ct);
                await AddAuditAsync(subscription.TenantId, "subscription.plan_changed", "subscription", subscription.Id, null, ct);
            }
        }
        if (!hadPendingChange && invoice.Purpose == "Renewal"
            && subscription.CurrentPeriodEndsAtUtc is { } periodEnd && invoice.PeriodStartUtc >= periodEnd)
        {
            var newest = await NewestPublishedVersionAsync(subscription.PlanId, ct, allowPausedPlan: true);
            if (newest is not null)
            {
                // Fix cycle 1 (P1-1): shared renewal-price determination,
                // checked even when the version does not move (see the
                // settlement twin in SubscriptionPaymentOperations).
                var (expectedTotal, expectedCurrency, _) =
                    await ResolveRenewalPriceAsync(subscription, newest, ct);
                // ENT same-plan re-snapshot guard (lifecycle twin).
                var resnapshotBlock = newest.Id != subscription.PlanVersionId
                        && invoice.Total == expectedTotal
                    ? await PendingDowngradeBlockAsync(subscription, newest.Id, ct) : null;
                if (resnapshotBlock is not null)
                    await AddAuditAsync(subscription.TenantId, "subscription.plan_change_blocked",
                        "subscription", subscription.Id, resnapshotBlock, ct);
                else if (invoice.Total == expectedTotal)
                {
                    if (newest.Id != subscription.PlanVersionId)
                    {
                        subscription.PlanVersionId = newest.Id; subscription.PlanId = newest.PlanId;
                        subscription.PlanVersionNumber = newest.VersionNumber; subscription.PlanNameSnapshot = newest.Name;
                        subscription.GracePeriodDays = newest.GracePeriodDays;
                    }
                    subscription.AgreedPrice = expectedTotal; subscription.Currency = expectedCurrency;
                }
            }
        }
        var wasPastDue = subscription.Status == SubscriptionStatus.PastDue;
        subscription.Status = SubscriptionStatus.Active;
        subscription.CurrentPeriodStartsAtUtc = invoice.PeriodStartUtc;
        subscription.CurrentPeriodEndsAtUtc = invoice.PeriodEndUtc;
        if (subscription.TrialStartedAtUtc is { } trialStart)
            subscription.TrialEndedAtUtc = FreezeTrialEnd(
                subscription.TrialEndedAtUtc ?? subscription.TrialEndsAtUtc,
                invoice.PeriodStartUtc > trialStart
                    ? invoice.PeriodStartUtc : UtcNow,
                trialStart);
        subscription.TrialEndsAtUtc = null;
        subscription.GraceEndsAtUtc = null;
        if (wasPastDue) subscription.GraceExtensionDays = 0;
        if (subscription.CancelAtUtc is { } cancelAt && invoice.PeriodStartUtc >= cancelAt)
        {
            subscription.CancelAtUtc = null; subscription.CancelledAtUtc = null;
        }
        subscription.ConcurrencyStamp = Guid.NewGuid();
        await ResolveAlertsForInvoiceAsync(invoice.Id, ct);
        await StageInboxAlertAsync(subscription.TenantId, SubscriptionAlertKind.PlanActive,
            subscription.PlanNameSnapshot, invoice.Id, invoice.Number, 0m, invoice.Currency,
            invoice.PeriodStartUtc, invoice.PeriodEndUtc, $"plan-active:{invoice.Id:N}", ct);
        await AddAuditAsync(subscription.TenantId, "invoice.settled", "invoice", invoice.Id,
            "Settled by overpayment credit balance.", ct);
        await AddAuditAsync(subscription.TenantId, "subscription.payment_activated", "subscription",
            subscription.Id, "Settled by overpayment credit balance.", ct);
        return true;
    }

    /// <summary>BILL-07 SoD (BILL-02 §8.2/§10.2): grant credit, void
    /// payment and record refund on a COMMISSION invoice require
    /// BOTH platform.subscriptions.manage (already guarded by the
    /// caller) and platform.commission.manage, fresh-checked in-layer
    /// before any mutation. Subscription invoices are unchanged.
    /// BILL-08 P1-3: the test is non-subscription, not
    /// equals-Commission — an unknown purpose fails closed into
    /// the both-keys rule, never into the single-key path.
    /// Returns the refusal to return, or null when the act may
    /// proceed.</summary>
    private async Task<SubscriptionResult<MoneyCorrectionDto>?>
        GuardCommissionCorrectionAsync(string? invoicePurpose, CancellationToken ct)
        => !InvoicePurposes.IsSubscriptionPurpose(invoicePurpose)
            ? await GuardPlatformAsync<MoneyCorrectionDto>(
                SubscriptionPermissionNames.PlatformCommissionManage, ct)
            : null;

    private SubscriptionResult<MoneyCorrectionDto>? RequireReason(string? reason)
        => CleanReason(reason) is null
            ? Fail<MoneyCorrectionDto>("subscription.validation",
                "Write the reason for this correction in plain words. It is kept on the record.")
            : null;

    public async Task<SubscriptionResult<MoneyCorrectionDto>> VoidInvoiceAsync(
        Guid tenantId, Guid invoiceId, VoidInvoiceRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<MoneyCorrectionDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (RequireReason(request?.Reason) is { } noReason) return noReason;
        return await RunCorrectionAsync(async innerCt =>
        {
            var invoice = await _db.Invoices.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == invoiceId && x.TenantId == tenantId, innerCt);
            if (invoice is null)
                return Fail<MoneyCorrectionDto>("subscription.invoice_not_found", "Invoice was not found.", 404);
            if (invoice.Status == InvoiceStatus.Void)
                return Fail<MoneyCorrectionDto>("subscription.invoice_void", "This invoice is already cancelled.", 409);
            // BILL-07 (§8.2): a commission invoice is never voidable —
            // claimed accruals and applied credit have no unclaim/
            // reversal model; errors correct forward via manual
            // adjustment, grant credit or recorded refund. Checked
            // before the applied-credit restore leg touches anything.
            // BILL-08 P1-3: non-subscription purposes fail closed
            // into the same refusal — only Initial/Renewal/
            // PlanChange bills are voidable here.
            if (!InvoicePurposes.IsSubscriptionPurpose(invoice.Purpose))
                return Fail<MoneyCorrectionDto>("subscription.commission_invoice_not_voidable",
                    "A commission bill cannot be cancelled. Correct it with a commission adjustment, credit, or a recorded refund instead.", 409);
            // §8.5.3 point (d): the credit-balance read below runs
            // under the per-tenant money lock.
            await LockCreditBalanceAsync(tenantId, innerCt);
            // Paid standing only as applied overpayment credit is not
            // real money on the bill: voiding returns it to the credit
            // balance instead of refusing with no payment to void.
            var appliedCredit = await AppliedCreditNetAsync(invoice, innerCt);
            if (invoice.Paid > appliedCredit)
                return Fail<MoneyCorrectionDto>("subscription.invoice_has_payments",
                    "Money is already recorded on this invoice. Void or refund that payment first, then cancel the invoice.", 409);
            var before = InvoiceFacts(invoice);
            var restored = appliedCredit > 0m
                ? await RestoreAppliedCreditAsync(invoice,
                    "Invoice cancelled; applied overpayment credit returned to the balance.", innerCt)
                : 0m;
            // A payment waiting on a now-cancelled invoice must not sit
            // pending unexplained: it is rejected with a tenant-visible
            // reason naming what happened.
            var pending = await _db.Payments.IgnoreQueryFilters()
                .Where(x => x.InvoiceId == invoice.Id && x.Status == ManualPaymentStatus.PendingReview)
                .ToListAsync(innerCt);
            foreach (var payment in pending)
            {
                payment.Status = ManualPaymentStatus.Rejected;
                payment.VerifiedAtUtc = UtcNow; payment.VerifiedBy = ActorId;
                payment.RejectionReason = "This bill was cancelled by the platform, so this payment was not needed. "
                    + CleanReason(request!.Reason);
                payment.ConcurrencyStamp = Guid.NewGuid();
                await AddAuditAsync(tenantId, "payment.rejected", "payment", payment.Id,
                    "Invoice voided by platform correction.", innerCt);
            }
            invoice.Status = InvoiceStatus.Void;
            invoice.ConcurrencyStamp = Guid.NewGuid();
            await ResolveAlertsForInvoiceAsync(invoice.Id, innerCt);
            // Admin-voiding the pending upgrade's bill withdraws
            // the change itself: markers clear so the shop can
            // request again instead of deadlocking on a bill
            // that no longer stands.
            if (invoice.Purpose == "PlanChange")
            {
                var owner = await _db.Subscriptions.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.Id == invoice.SubscriptionId
                        && x.TenantId == tenantId, innerCt);
                if (owner is not null
                    && owner.PendingChangeKind == PendingChangeKinds.Upgrade
                    && owner.PendingPlanVersionId is not null
                    && (owner.PendingChangeRequestedAtUtc is not { } reqAt
                        || invoice.IssuedAtUtc >= reqAt))
                {
                    ClearPendingChangeMarkers(owner);
                    await AddAuditAsync(tenantId, "subscription.plan_change_cancelled",
                        "subscription", owner.Id,
                        "Pending upgrade withdrawn because its bill was cancelled by the platform; "
                        + "the shop can request the upgrade again.", innerCt);
                }
            }
            var row = StageCorrection(tenantId, invoice.SubscriptionId, invoice.Id, null,
                MoneyCorrectionKind.VoidInvoice, 0m, invoice.Currency, 0,
                request!.Reason, before, InvoiceFacts(invoice)
                    + (restored > 0m ? $"; {CorrectionMoney(restored, invoice.Currency)} applied credit returned to the balance" : "")
                    + (pending.Count > 0 ? $"; {pending.Count} waiting payment(s) rejected with the reason" : ""));
            await AddAuditAsync(tenantId, "invoice.voided", "invoice", invoice.Id, request.Reason, innerCt);
            return SubscriptionResult<MoneyCorrectionDto>.Success(ToCorrectionDto(row));
        }, notifyTenant: false, tenantId, ct);
    }

    /// <summary>What part of an approved payment actually settled its
    /// invoice: the amount minus any overpayment credit recorded for it.</summary>
    private async Task<decimal> AllocatedAsync(ManualPayment payment, CancellationToken ct)
    {
        var excess = await _db.MoneyCorrections.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.PaymentId == payment.Id && x.Kind == MoneyCorrectionKind.OverpaymentCredit)
            .SumAsync(x => (decimal?)x.Amount, ct) ?? 0m;
        return Math.Max(0m, payment.Amount - excess);
    }

    /// <summary>Refunded part of the ALLOCATED amount only: a Refund row
    /// records the whole hand-back, and its CreditRefunded companion
    /// row records the excess-credit part of it, so the allocated part
    /// is the difference.</summary>
    private async Task<decimal> RefundedAsync(Guid paymentId, CancellationToken ct)
    {
        var refunded = await _db.MoneyCorrections.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.PaymentId == paymentId && x.Kind == MoneyCorrectionKind.Refund)
            .SumAsync(x => (decimal?)x.Amount, ct) ?? 0m;
        var creditRefunded = await _db.MoneyCorrections.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.PaymentId == paymentId && x.Kind == MoneyCorrectionKind.CreditRefunded)
            .SumAsync(x => (decimal?)x.Amount, ct) ?? 0m;
        return Math.Max(0m, refunded - creditRefunded);
    }

    private static void ReopenInvoice(SubscriptionInvoice invoice, DateTime now)
    {
        invoice.Status = invoice.Paid >= invoice.Total ? InvoiceStatus.Paid
            : invoice.DueAtUtc < now ? InvoiceStatus.Overdue : InvoiceStatus.Issued;
        invoice.ConcurrencyStamp = Guid.NewGuid();
    }

    public async Task<SubscriptionResult<MoneyCorrectionDto>> VoidPaymentAsync(
        Guid paymentId, VoidPaymentRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<MoneyCorrectionDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (RequireReason(request?.Reason) is { } noReason) return noReason;
        Guid tenantId = Guid.Empty;
        string? invoicePurpose = null;
        var result = await RunCorrectionAsync(async innerCt =>
        {
            var payment = await _db.Payments.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == paymentId, innerCt);
            if (payment is null)
                return Fail<MoneyCorrectionDto>("subscription.payment_not_found", "Payment was not found.", 404);
            tenantId = payment.TenantId;
            if (payment.Status is not (ManualPaymentStatus.PendingReview or ManualPaymentStatus.Approved))
                return Fail<MoneyCorrectionDto>("subscription.payment_not_voidable",
                    $"A {payment.Status} payment cannot be voided.", 409);
            var invoice = await _db.Invoices.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == payment.InvoiceId && x.TenantId == payment.TenantId, innerCt);
            if (invoice is null)
                return Fail<MoneyCorrectionDto>("subscription.invoice_not_found", "Payment invoice was not found.", 409);
            // BILL-08 P1-2: the per-tenant money lock is taken
            // BEFORE the both-keys guard and its clawback leg.
            // Commission issuance spends overpayment excess under
            // this same lock (§8.5.3), so a guard checked outside
            // it could pass single-key while a concurrent issuance
            // was applying this payment's excess to a commission
            // invoice — and the clawback below would then reopen
            // that commission bill without the commission key.
            // Inside the lock the applied-credit set is stable:
            // issuance either committed before us (the guard sees
            // its CreditApplied row and refuses single-key) or
            // waits behind us (and then finds the excess reversed,
            // never applied). BILL-07 SoD (§8.2): voiding a
            // payment on a commission invoice — or one whose
            // overpayment excess was applied to a commission (or
            // unknown-purpose, P1-3) invoice the clawback leg
            // would reopen — requires both platform keys, checked
            // before mutation.
            await LockCreditBalanceAsync(payment.TenantId, innerCt);
            if (await GuardCommissionCorrectionAsync(invoice.Purpose, innerCt) is { } denied)
                return denied;
            if (payment.Status == ManualPaymentStatus.Approved)
            {
                var clawbackPurposes = await _db.MoneyCorrections.IgnoreQueryFilters().AsNoTracking()
                    .Where(x => x.PaymentId == payment.Id && x.InvoiceId != null
                        && x.InvoiceId != invoice.Id
                        && x.Kind == MoneyCorrectionKind.CreditApplied)
                    .Select(x => x.InvoiceId!.Value).Distinct().ToListAsync(innerCt);
                if (clawbackPurposes.Count > 0 && await _db.Invoices.IgnoreQueryFilters()
                        .AnyAsync(x => clawbackPurposes.Contains(x.Id)
                            && !InvoicePurposes.SubscriptionPurposes.Contains(x.Purpose), innerCt)
                    && await GuardCommissionCorrectionAsync(
                        InvoicePurposes.Commission, innerCt) is { } clawbackDenied)
                    return clawbackDenied;
            }
            invoicePurpose = invoice.Purpose;
            var before = $"{InvoiceFacts(invoice)}; payment {CorrectionMoney(payment.Amount, payment.Currency)} {payment.Status}";
            var reversed = 0m;
            var excessReversed = 0m;
            var clawedBack = 0m;
            if (payment.Status == ManualPaymentStatus.Approved)
            {
                // Reverse only what still stands allocated: refunds
                // already handed back reduced the invoice when recorded.
                reversed = Math.Max(0m, await AllocatedAsync(payment, innerCt)
                    - await RefundedAsync(payment.Id, innerCt));
                reversed = Math.Min(reversed, invoice.Paid);
                invoice.Paid -= reversed;
                ReopenInvoice(invoice, UtcNow);
                // Must-fix 2: voiding also reverses the overpayment
                // excess. Unspent balance is removed (CreditReversed);
                // excess already applied to a later invoice is taken
                // back off that invoice (CreditClawedBack, reopening
                // it) — voided money must not keep paying later bills.
                // The money lock already stands (taken before the
                // both-keys guard above, P1-2).
                var ledger = await CreditLedgerAsync(payment.TenantId, payment.Currency, innerCt);
                excessReversed = CreditRemainingFor(ledger, payment.Id);
                if (excessReversed > 0m)
                {
                    StageCorrection(payment.TenantId, invoice.SubscriptionId, invoice.Id, payment.Id,
                        MoneyCorrectionKind.CreditReversed, excessReversed, payment.Currency, 0,
                        request!.Reason, before,
                        $"{CorrectionMoney(excessReversed, payment.Currency)} unspent overpayment credit removed because its payment was voided");
                    await AddAuditAsync(payment.TenantId, "payment.credit_reversed", "payment", payment.Id,
                        "Unspent overpayment credit removed on payment void.", innerCt);
                }
                foreach (var group in ledger
                    .Where(x => x.PaymentId == payment.Id && x.InvoiceId is not null)
                    .GroupBy(x => x.InvoiceId!.Value))
                {
                    var net = group.Sum(x => x.Kind switch
                    {
                        MoneyCorrectionKind.CreditApplied => x.Amount,
                        MoneyCorrectionKind.CreditClawedBack => -x.Amount,
                        MoneyCorrectionKind.CreditRestored => -x.Amount,
                        _ => 0m,
                    });
                    if (net <= 0m) continue;
                    var target = await _db.Invoices.IgnoreQueryFilters()
                        .FirstOrDefaultAsync(x => x.Id == group.Key && x.TenantId == payment.TenantId, innerCt);
                    if (target is null) continue;
                    var portion = Math.Min(net, target.Paid);
                    if (portion <= 0m) continue;
                    var targetBefore = InvoiceFacts(target);
                    target.Paid -= portion;
                    if (target.Status != InvoiceStatus.Void) ReopenInvoice(target, UtcNow);
                    else target.ConcurrencyStamp = Guid.NewGuid();
                    StageCorrection(payment.TenantId, target.SubscriptionId, target.Id, payment.Id,
                        MoneyCorrectionKind.CreditClawedBack, portion, payment.Currency, 0,
                        request!.Reason, targetBefore,
                        InvoiceFacts(target)
                            + $"; {CorrectionMoney(portion, payment.Currency)} applied overpayment credit taken back because its payment was voided");
                    await AddAuditAsync(payment.TenantId, "payment.credit_clawed_back", "invoice", target.Id,
                        "Applied overpayment credit taken back on source payment void.", innerCt);
                    clawedBack += portion;
                }
            }
            payment.Status = ManualPaymentStatus.Voided;
            payment.VerifiedAtUtc = UtcNow; payment.VerifiedBy = ActorId;
            payment.VerificationReason = CleanReason(request!.Reason);
            payment.RejectionReason = "This payment record was cancelled by the platform. "
                + CleanReason(request.Reason);
            payment.ConcurrencyStamp = Guid.NewGuid();
            var row = StageCorrection(payment.TenantId, invoice.SubscriptionId, invoice.Id, payment.Id,
                MoneyCorrectionKind.VoidPayment, reversed + excessReversed + clawedBack, payment.Currency, 0,
                request.Reason, before,
                $"{InvoiceFacts(invoice)}; payment Voided, {CorrectionMoney(reversed, payment.Currency)} taken off the bill"
                + (excessReversed > 0m ? $", {CorrectionMoney(excessReversed, payment.Currency)} unspent overpayment credit removed" : "")
                + (clawedBack > 0m ? $", {CorrectionMoney(clawedBack, payment.Currency)} applied credit taken back off later bill(s)" : "")
                + ". The subscription itself was not changed — suspend it separately if needed.");
            await AddAuditAsync(payment.TenantId, "payment.voided", "payment", payment.Id, request.Reason, innerCt);
            return SubscriptionResult<MoneyCorrectionDto>.Success(ToCorrectionDto(row));
        }, notifyTenant: false, tenantId, ct);
        // §8.2: commission corrections change no entitlement.
        if (result.IsSuccess && InvoicePurposes.IsSubscriptionPurpose(invoicePurpose))
            NotifyEntitlementChanged(result.Value!.TenantId);
        return result;
    }

    public async Task<SubscriptionResult<MoneyCorrectionDto>> GrantCreditAsync(
        Guid tenantId, GrantCreditRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<MoneyCorrectionDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (RequireReason(request?.Reason) is { } noReason) return noReason;
        if (request is null || request.Amount <= 0m
            || decimal.Round(request.Amount, 2) != request.Amount)
            return Fail<MoneyCorrectionDto>("subscription.validation",
                "Credit amount must be more than zero with at most two decimal places.");
        string? invoicePurpose = null;
        var result = await RunCorrectionAsync(async innerCt =>
        {
            var invoice = await _db.Invoices.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == request.InvoiceId && x.TenantId == tenantId, innerCt);
            if (invoice is null)
                return Fail<MoneyCorrectionDto>("subscription.invoice_not_found", "Invoice was not found.", 404);
            invoicePurpose = invoice.Purpose;
            // BILL-07 SoD (§8.2): grant credit on a commission invoice
            // (incl. the final-debt write-off path) requires both keys.
            if (await GuardCommissionCorrectionAsync(invoice.Purpose, innerCt) is { } denied)
                return denied;
            // §8.5.3 point (d): grant credit serializes on the money
            // lock with every other credit-balance mutation.
            await LockCreditBalanceAsync(tenantId, innerCt);
            // Like cash recording: a payment awaiting review is
            // verified or rejected first — granting credit beside
            // it would settle the bill under the waiting payment
            // and strand the tenant's money in the queue.
            if (await _db.Payments.IgnoreQueryFilters().AnyAsync(x =>
                    x.InvoiceId == invoice.Id
                    && x.Status == ManualPaymentStatus.PendingReview, innerCt))
                return Fail<MoneyCorrectionDto>("subscription.payment_pending",
                    "A payment for this invoice is already awaiting review; verify or reject it before granting credit.", 409);
            // Legacy full-price upgrade bill reprices first, so
            // credit is judged against the prorated difference.
            if (invoice.Purpose == "PlanChange")
            {
                var owner = await _db.Subscriptions.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.Id == invoice.SubscriptionId
                        && x.TenantId == tenantId, innerCt);
                if (owner is not null)
                    await NormalizeLegacyUpgradeBillAsync(owner, invoice, innerCt);
            }
            var outstanding = invoice.Total - invoice.Paid;
            if (invoice.Status == InvoiceStatus.Void)
                return Fail<MoneyCorrectionDto>("subscription.invoice_settled",
                    "This invoice was cancelled, so credit cannot be added to it.", 409);
            // Already-settled bill: excess credit only, held for
            // the next bill — no generic activation/period move
            // over a bill that already settled.
            if (invoice.Status == InvoiceStatus.Paid && outstanding <= 0m)
            {
                var settledBefore = InvoiceFacts(invoice);
                var settledPayment = new ManualPayment
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, InvoiceId = invoice.Id,
                    IdempotencyKey = $"platform-credit-{Guid.NewGuid():N}",
                    Amount = request.Amount, Currency = invoice.Currency, Method = "Credit",
                    Reference = $"CREDIT-{invoice.Number}-{Guid.NewGuid():N}"[..40],
                    PaidAtUtc = UtcNow, Remarks = CleanReason(request.Reason),
                    Status = ManualPaymentStatus.Approved, Source = PaymentSource.PlatformRecorded,
                    SubmittedAtUtc = UtcNow, SubmittedBy = ActorId,
                    VerifiedAtUtc = UtcNow, VerifiedBy = ActorId,
                    VerificationReason = CleanReason(request.Reason),
                };
                _db.Payments.Add(settledPayment);
                StageCorrection(tenantId, invoice.SubscriptionId, invoice.Id, settledPayment.Id,
                    MoneyCorrectionKind.OverpaymentCredit, request.Amount, invoice.Currency, 0,
                    request.Reason, settledBefore,
                    $"{InvoiceFacts(invoice)}; {CorrectionMoney(request.Amount, invoice.Currency)} credit held for the next bill (bill already settled; subscription unchanged)");
                var settledRow = StageCorrection(tenantId, invoice.SubscriptionId, invoice.Id, settledPayment.Id,
                    MoneyCorrectionKind.Credit, request.Amount, invoice.Currency, 0,
                    request.Reason, settledBefore,
                    $"{InvoiceFacts(invoice)}; credit of {CorrectionMoney(request.Amount, invoice.Currency)} granted as held balance (no money moved, subscription unchanged)");
                await AddAuditAsync(tenantId, "payment.credit_granted", "payment", settledPayment.Id, request.Reason, innerCt);
                return SubscriptionResult<MoneyCorrectionDto>.Success(ToCorrectionDto(settledRow));
            }
            if (invoice.Status is not (InvoiceStatus.Issued or InvoiceStatus.Overdue) || outstanding <= 0m)
                return Fail<MoneyCorrectionDto>("subscription.invoice_settled",
                    "This invoice has nothing still owed, so credit cannot be added to it.", 409);
            if (request.Amount > outstanding)
                return Fail<MoneyCorrectionDto>("subscription.credit_too_large",
                    $"Credit cannot be more than the {CorrectionMoney(outstanding, invoice.Currency)} still owed on this invoice.");
            var before = InvoiceFacts(invoice);
            // Credit settles through the ONE settlement path as a clearly
            // labelled platform-recorded payment, so partial/full credit,
            // plan-change timing and activation behave exactly like money.
            var payment = new ManualPayment
            {
                Id = Guid.NewGuid(), TenantId = tenantId, InvoiceId = invoice.Id,
                IdempotencyKey = $"platform-credit-{Guid.NewGuid():N}",
                Amount = request.Amount, Currency = invoice.Currency, Method = "Credit",
                Reference = $"CREDIT-{invoice.Number}-{Guid.NewGuid():N}"[..40],
                PaidAtUtc = UtcNow, Remarks = CleanReason(request.Reason),
                Status = ManualPaymentStatus.Approved, Source = PaymentSource.PlatformRecorded,
                SubmittedAtUtc = UtcNow, SubmittedBy = ActorId,
                VerifiedAtUtc = UtcNow, VerifiedBy = ActorId,
                VerificationReason = CleanReason(request.Reason),
            };
            _db.Payments.Add(payment);
            var failure = await SettleApprovedPaymentAsync(payment, invoice, innerCt);
            if (failure is not null)
                return Fail<MoneyCorrectionDto>(failure.Failure!.Code, failure.Failure.Message, failure.Failure.HttpStatus);
            var row = StageCorrection(tenantId, invoice.SubscriptionId, invoice.Id, payment.Id,
                MoneyCorrectionKind.Credit, request.Amount, invoice.Currency, 0,
                request.Reason, before,
                $"{InvoiceFacts(invoice)}; credit of {CorrectionMoney(request.Amount, invoice.Currency)} granted (no money moved)");
            await AddAuditAsync(tenantId, "payment.credit_granted", "payment", payment.Id, request.Reason, innerCt);
            return SubscriptionResult<MoneyCorrectionDto>.Success(ToCorrectionDto(row));
        }, notifyTenant: false, tenantId, ct);
        // §8.2: fully credited commission invoice is Paid with no
        // activation and no entitlement signal.
        if (result.IsSuccess && InvoicePurposes.IsSubscriptionPurpose(invoicePurpose))
            NotifyEntitlementChanged(tenantId);
        return result;
    }

    public async Task<SubscriptionResult<MoneyCorrectionDto>> RecordRefundAsync(
        Guid paymentId, RecordRefundRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<MoneyCorrectionDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (RequireReason(request?.Reason) is { } noReason) return noReason;
        if (request is null || request.Amount <= 0m
            || decimal.Round(request.Amount, 2) != request.Amount)
            return Fail<MoneyCorrectionDto>("subscription.validation",
                "Refund amount must be more than zero with at most two decimal places.");
        string? invoicePurpose = null;
        var result = await RunCorrectionAsync(async innerCt =>
        {
            var payment = await _db.Payments.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == paymentId, innerCt);
            if (payment is null)
                return Fail<MoneyCorrectionDto>("subscription.payment_not_found", "Payment was not found.", 404);
            if (payment.Status != ManualPaymentStatus.Approved)
                return Fail<MoneyCorrectionDto>("subscription.payment_not_refundable",
                    "Only an approved payment can be refunded. Void a waiting payment instead.", 409);
            // Must-fix 2: a credit payment is platform-granted value —
            // no money moved, so there is nothing to hand back. Voiding
            // it takes the credit off the bill instead.
            if (string.Equals(payment.Method, "Credit", StringComparison.OrdinalIgnoreCase))
                return Fail<MoneyCorrectionDto>("subscription.credit_not_refundable",
                    "This is credit given by the platform, not money the tenant paid, so it cannot be handed back. Cancel (void) this credit payment instead to take it off the bill.", 409);
            var invoice = await _db.Invoices.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == payment.InvoiceId && x.TenantId == payment.TenantId, innerCt);
            if (invoice is null)
                return Fail<MoneyCorrectionDto>("subscription.invoice_not_found", "Payment invoice was not found.", 409);
            invoicePurpose = invoice.Purpose;
            // BILL-07 SoD (§8.2): record refund on a commission
            // invoice requires both keys; allocation/credit legs move
            // Paid only, never the subscription.
            if (await GuardCommissionCorrectionAsync(invoice.Purpose, innerCt) is { } denied)
                return denied;
            // The unspent overpayment excess is refundable too, and is
            // handed back FIRST: the settled bill stays settled until
            // the excess is exhausted, only then does a refund reopen it.
            await LockCreditBalanceAsync(payment.TenantId, innerCt);
            var ledger = await CreditLedgerAsync(payment.TenantId, payment.Currency, innerCt);
            var excessRemaining = CreditRemainingFor(ledger, payment.Id);
            var allocatedRefundable = Math.Max(0m, Math.Min(
                await AllocatedAsync(payment, innerCt) - await RefundedAsync(payment.Id, innerCt),
                invoice.Paid));
            var refundable = excessRemaining + allocatedRefundable;
            if (request.Amount > refundable)
                return Fail<MoneyCorrectionDto>("subscription.refund_too_large",
                    $"At most {CorrectionMoney(refundable, payment.Currency)} can still be refunded on this payment"
                    + (excessRemaining > 0m
                        ? $" (including {CorrectionMoney(excessRemaining, payment.Currency)} extra held as credit)." : "."));
            var fromExcess = Math.Min(request.Amount, excessRemaining);
            var fromAllocated = request.Amount - fromExcess;
            var before = InvoiceFacts(invoice)
                + (excessRemaining > 0m ? $"; extra held as credit {CorrectionMoney(excessRemaining, payment.Currency)}" : "");
            if (fromAllocated > 0m)
            {
                invoice.Paid -= fromAllocated;
                ReopenInvoice(invoice, UtcNow);
            }
            if (fromExcess > 0m)
                StageCorrection(payment.TenantId, invoice.SubscriptionId, invoice.Id, payment.Id,
                    MoneyCorrectionKind.CreditRefunded, fromExcess, payment.Currency, 0,
                    request.Reason, before,
                    $"{CorrectionMoney(fromExcess, payment.Currency)} of overpayment credit handed back; "
                    + $"{CorrectionMoney(excessRemaining - fromExcess, payment.Currency)} extra still held as credit");
            var row = StageCorrection(payment.TenantId, invoice.SubscriptionId, invoice.Id, payment.Id,
                MoneyCorrectionKind.Refund, request.Amount, payment.Currency, 0,
                request.Reason, before,
                $"{InvoiceFacts(invoice)}; {CorrectionMoney(request.Amount, payment.Currency)} recorded as handed back to the tenant"
                + (fromExcess > 0m ? $" ({CorrectionMoney(fromExcess, payment.Currency)} of it from the extra held as credit)" : "")
                + ". The subscription itself was not changed — suspend or extend separately if needed.");
            await AddAuditAsync(payment.TenantId, "payment.refunded", "payment", payment.Id, request.Reason, innerCt);
            return SubscriptionResult<MoneyCorrectionDto>.Success(ToCorrectionDto(row));
        }, notifyTenant: false, Guid.Empty, ct);
        if (result.IsSuccess && InvoicePurposes.IsSubscriptionPurpose(invoicePurpose))
            NotifyEntitlementChanged(result.Value!.TenantId);
        return result;
    }

    public async Task<SubscriptionResult<MoneyCorrectionDto>> ExtendPaidPeriodAsync(
        Guid tenantId, ExtendPaidPeriodRequest request, CancellationToken ct = default)
    {
        if (await GuardPlatformAsync<MoneyCorrectionDto>(SubscriptionPermissionNames.PlatformManage, ct) is { } denied) return denied;
        if (RequireReason(request?.Reason) is { } noReason) return noReason;
        if (request is null || request.AdditionalDays is < 1 or > 365)
            return Fail<MoneyCorrectionDto>("subscription.validation", "Add between 1 and 365 days.");
        return await RunCorrectionAsync(async innerCt =>
        {
            var subscription = await _db.Subscriptions.IgnoreQueryFilters()
                .Where(x => x.TenantId == tenantId
                    && (x.Status == SubscriptionStatus.Active || x.Status == SubscriptionStatus.PastDue)
                    && x.CurrentPeriodEndsAtUtc != null)
                .OrderByDescending(x => x.StartsAtUtc)
                .FirstOrDefaultAsync(innerCt);
            if (subscription is null)
                return Fail<MoneyCorrectionDto>("subscription.no_paid_period",
                    "This business has no running paid period to extend. Use grace extension or reactivate first.", 409);
            var oldEnd = subscription.CurrentPeriodEndsAtUtc!.Value;
            var newEnd = oldEnd.AddDays(request.AdditionalDays);
            var before = $"Paid period ends {oldEnd:yyyy-MM-dd}, status {subscription.Status}";
            subscription.CurrentPeriodEndsAtUtc = newEnd;
            // A cancellation scheduled exactly at the old period end
            // moves with it; a grace window already running extends too.
            if (subscription.CancelAtUtc == oldEnd) subscription.CancelAtUtc = newEnd;
            if (subscription.GraceEndsAtUtc is { } grace)
                subscription.GraceEndsAtUtc = grace.AddDays(request.AdditionalDays);
            subscription.ConcurrencyStamp = Guid.NewGuid();
            var row = StageCorrection(tenantId, subscription.Id, null, null,
                MoneyCorrectionKind.ExtendPaidPeriod, 0m, subscription.Currency,
                request.AdditionalDays, request.Reason, before,
                $"Paid period ends {newEnd:yyyy-MM-dd} (+{request.AdditionalDays} day(s)), status {subscription.Status}");
            await AddAuditAsync(tenantId, "subscription.paid_period_extended", "subscription",
                subscription.Id, request.Reason, innerCt);
            return SubscriptionResult<MoneyCorrectionDto>.Success(ToCorrectionDto(row));
        }, notifyTenant: true, tenantId, ct);
    }

    public async Task<SubscriptionPage<MoneyCorrectionDto>> ListMoneyCorrectionsAsync(
        Guid tenantId, int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardPlatformListAsync(SubscriptionPermissionNames.PlatformManage, ct))
            return Page(Array.Empty<MoneyCorrectionDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        var query = _db.MoneyCorrections.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return Page(rows.Select(ToCorrectionDto).ToList(), page, pageSize, total);
    }

    public async Task<SubscriptionPage<ManualPaymentDto>> ListTenantPaymentsForPlatformAsync(
        Guid tenantId, int page, int pageSize, CancellationToken ct = default)
    {
        if (!await GuardPlatformListAsync(SubscriptionPermissionNames.PlatformManage, ct))
            return Page(Array.Empty<ManualPaymentDto>(), Math.Max(1, page), Math.Clamp(pageSize, 1, 100), 0);
        (page, pageSize) = NormalizePage(page, pageSize);
        var query = _db.Payments.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId);
        var total = await query.CountAsync(ct);
        var items = await (from p in query
                           join i in _db.Invoices.IgnoreQueryFilters().AsNoTracking() on p.InvoiceId equals i.Id
                           orderby p.SubmittedAtUtc descending
                           select new ManualPaymentDto(p.Id, p.InvoiceId, p.Amount, p.Currency, p.Method, p.Reference,
                               p.PaidAtUtc, p.Status, p.SubmittedAtUtc, p.Remarks, p.Source, p.TenantId, i.Number,
                               null, p.RejectionReason, p.ProofUrl, null, null, i.Total, i.Total - i.Paid, null,
                               i.Purpose, p.SenderName, p.SenderMobile,
                               p.VerifiedAtUtc, p.VerifiedBy, null, p.VerificationReason))
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(ct);
        return Page(items, page, pageSize, total);
    }
}
