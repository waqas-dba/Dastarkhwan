using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Subscription.Tests.Support;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// Independent-review fixes on the prorated plan-change policy:
/// credit double-spend, pre-issued renewal supersede, PastDue /
/// Expired recovery, trial proration, legacy full-price bills,
/// cancellation money, early-paid downgrade, same-plan
/// agreement, grant-credit gates, zero-due/admin-void/scheduled
/// -cancel gates. Branch-limit legs live in Store tests.
/// </summary>
public sealed class PlanChangeReviewFixTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
        { Now = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly SubscriptionEntitlementReader _reader;
    private readonly FakeUsage _usage = new();

    public PlanChangeReviewFixTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true),
            usage: _usage);
        _reader = new SubscriptionEntitlementReader(_db, _time);
    }

    private sealed class FakeUsage : ISubscriptionUsagePort
    {
        public int ActiveBranches = 1;
        public Task<SubscriptionUsageDto?> GetUsageAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<SubscriptionUsageDto?>(
                new SubscriptionUsageDto(ActiveBranches, false, false, false,
                    false, false, MaxEmployeesOnBranch: 0, MaxZonesOnBranch: 0));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private async Task<Guid> PublishedPlanAsync(string code, decimal monthly,
        decimal branches = 3)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(
            code, $"Plan {code}", null, PlanVisibility.Public, 1, false,
            monthly, monthly * 10, "PKR", 0, 3,
            PlanFixture.Complete(new[]
            {
                new EntitlementInput("store.digital_menu", true),
                new EntitlementInput(KnownEntitlementKeys.StoreMaxBranches,
                    NumericValue: branches),
                new EntitlementInput(
                    KnownEntitlementKeys.StoreMaxEmployeesPerBranch, NumericValue: 5),
                new EntitlementInput(
                    KnownEntitlementKeys.DeliveryMaxZonesPerBranch, NumericValue: 3),
            })));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        var published = await _service.PublishAsync(created.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Message);
        return published.Value!.PublishedVersionId!.Value;
    }

    private async Task ActivateAsync(Guid tenantId, Guid versionId, string key,
        int trialDays = 0)
    {
        _tenant.Id = tenantId;
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, versionId, BillingCycle.Monthly, TrialDays: trialDays));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Message);
        if (trialDays == 0)
        {
            var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
            if (invoice.Total > 0)
            {
                var payment = await SubmitAsync(invoice.Id, invoice.Total, key);
                Assert.True((await _service.VerifyPaymentAsync(payment.Id, true,
                    new VerifyManualPaymentRequest())).IsSuccess);
            }
        }
        _db.ChangeTracker.Clear();
    }

    private async Task<ManualPaymentDto> SubmitAsync(
        Guid invoiceId, decimal amount, string key)
    {
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoiceId, "BankTransfer", $"REF-{key}",
            _time.Now.UtcDateTime, amount, null, key,
            SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess, payment.Failure?.Message);
        return payment.Value!;
    }

    private async Task VerifyAsync(Guid paymentId)
        => Assert.True((await _service.VerifyPaymentAsync(paymentId, true,
            new VerifyManualPaymentRequest())).IsSuccess);

    private async Task<TenantSubscription> RowAsync(Guid tenantId)
    {
        _db.ChangeTracker.Clear();
        return await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
    }

    private async Task<SubscriptionInvoice> InvoiceAsync(Guid invoiceId)
    {
        _db.ChangeTracker.Clear();
        return await _db.Invoices.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == invoiceId);
    }

    private async Task<decimal> HeldCreditAsync(Guid tenantId)
    {
        _db.ChangeTracker.Clear();
        var rows = await _db.MoneyCorrections.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId).ToListAsync();
        return rows.GroupBy(x => x.PaymentId).Sum(g => Math.Max(0m, g.Sum(x =>
            x.Kind switch
            {
                MoneyCorrectionKind.OverpaymentCredit => x.Amount,
                MoneyCorrectionKind.CreditRestored => x.Amount,
                MoneyCorrectionKind.CreditApplied => -x.Amount,
                MoneyCorrectionKind.CreditRefunded => -x.Amount,
                MoneyCorrectionKind.CreditReversed => -x.Amount,
                _ => 0m,
            })));
    }

    // 1 -----------------------------------------------------------------
    [Fact]
    public async Task Two_credit_rows_same_payment_spend_once()
    {
        var basic = await PublishedPlanAsync("BASIC", 2000m);
        var pro = await PublishedPlanAsync("PRO", 3000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "dbl1");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var payment = await SubmitAsync(
            change.Value!.PendingChangeInvoiceId!.Value, 1300m, "dbl1-pay");
        // Target unavailable at settlement: excess 300 + allocated
        // 1000 both become credit rows on the SAME payment.
        var proPlanId = (await _db.PlanVersions.SingleAsync(x => x.Id == pro)).PlanId;
        (await _db.Plans.SingleAsync(x => x.Id == proPlanId)).Status = PlanStatus.Archived;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await VerifyAsync(payment.Id);
        Assert.Equal(1300m, await HeldCreditAsync(tenantId));
        Assert.Equal(2, await _db.MoneyCorrections.IgnoreQueryFilters()
            .CountAsync(x => x.PaymentId == payment.Id
                && x.Kind == MoneyCorrectionKind.OverpaymentCredit));

        _tenant.Id = tenantId;
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Message);
        Assert.Equal(2000m, renewal.Value!.Total);
        Assert.Equal(1300m, renewal.Value.Paid); // not 2000
        Assert.Equal(700m, renewal.Value.Outstanding);
        Assert.Equal(0m, await HeldCreditAsync(tenantId));
    }

    // 2 -----------------------------------------------------------------
    [Fact]
    public async Task Preissued_renewal_superseded_on_upgrade_partpaid_becomes_credit()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "pre1");
        _tenant.Id = tenantId;
        var early = await _service.RenewAsync();
        Assert.True(early.IsSuccess, early.Failure?.Message);
        Assert.Equal(1000m, early.Value!.Total);
        // Part-pay the pre-issued renewal.
        var part = await SubmitAsync(early.Value.Id, 400m, "pre1-part");
        await VerifyAsync(part.Id);

        _time.Now = _time.Now.AddDays(15); // diff 1000 x 15/30 = 500
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        Assert.Equal(500m, change.Value!.PendingChangeAmountDue);
        // Superseded renewal's 400 credit settled part of the diff.
        Assert.Equal(400m, change.Value.PendingChangeAmountPaid);
        Assert.Equal(100m, change.Value.PendingChangeAmountOutstanding);
        Assert.Equal(InvoiceStatus.Void,
            (await InvoiceAsync(early.Value.Id)).Status);

        var rest = await SubmitAsync(
            change.Value.PendingChangeInvoiceId!.Value, 100m, "pre1-rest");
        await VerifyAsync(rest.Id);
        Assert.Equal(pro, (await RowAsync(tenantId)).PlanVersionId);
        // Renewal reissues at the full new price, no undercharge.
        _tenant.Id = tenantId;
        var renewal = await _service.RenewAsync();
        Assert.Equal(2000m, renewal.Value!.Total);
        Assert.Equal(0m, renewal.Value.Paid);
    }

    [Fact]
    public async Task Settlement_advancing_period_expires_pending_upgrade_to_credit()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "adv1");
        var row = await RowAsync(tenantId);
        var periodEnd = row.CurrentPeriodEndsAtUtc!.Value;
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        var part = await SubmitAsync(
            change.Value!.PendingChangeInvoiceId!.Value, 400m, "adv1-part");
        await VerifyAsync(part.Id);

        // Legacy renewal bill for the NEXT period standing beside
        // the upgrade (seeded after the request, as pre-policy
        // rows stand). Settling it once its period starts
        // advances the period past the upgrade's window.
        var renewalBill = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = tenantId, SubscriptionId = row.Id,
            Number = "INV-ADV-1", OperationKey = $"cycle:{row.Id:N}:{periodEnd.Ticks}",
            Purpose = "Renewal", IssuedAtUtc = _time.Now.UtcDateTime,
            DueAtUtc = periodEnd.AddDays(3), PeriodStartUtc = periodEnd,
            PeriodEndUtc = periodEnd.AddDays(30), Currency = "PKR",
            Subtotal = 1000m, Total = 1000m, Paid = 0m,
            Status = InvoiceStatus.Issued,
        };
        _db.Invoices.Add(renewalBill);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        _time.Now = _time.Now.AddDays(31);
        _tenant.Id = tenantId;
        var pay = await SubmitAsync(renewalBill.Id, 1000m, "adv1-renew");
        await VerifyAsync(pay.Id);
        row = await RowAsync(tenantId);
        Assert.Equal(basic, row.PlanVersionId);
        Assert.Null(row.PendingPlanVersionId);
        Assert.Equal(SubscriptionStatus.Active, row.Status);
        Assert.Equal(periodEnd, row.CurrentPeriodStartsAtUtc);
        Assert.Equal(400m, await HeldCreditAsync(tenantId));
    }

    // 3 -----------------------------------------------------------------
    [Fact]
    public async Task PastDue_expiry_expires_upgrade_and_cancel_accept_recover_expired()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);

        // Lifecycle PastDue -> Expired converts part-payment.
        // (Requesting the change after the period ended now
        // refuses pay/renew-first, so the PastDue-with-pending
        // shape is seeded as legacy rows stand.)
        var t1 = Guid.NewGuid();
        await ActivateAsync(t1, basic, "exp1");
        _tenant.Id = t1;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var part = await SubmitAsync(
            change.Value!.PendingChangeInvoiceId!.Value, 400m, "exp1-part");
        await VerifyAsync(part.Id);
        var seeded = await RowAsync(t1);
        seeded.Status = SubscriptionStatus.PastDue;
        seeded.GraceEndsAtUtc = _time.Now.UtcDateTime.AddDays(-1);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await _service.ProcessDueAsync(50);
        var row = await RowAsync(t1);
        Assert.Equal(SubscriptionStatus.Expired, row.Status);
        Assert.Null(row.PendingPlanVersionId);
        Assert.Equal(400m, await HeldCreditAsync(t1));
        // Renewal no longer deadlocked; credit applies.
        _tenant.Id = t1;
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Message);
        Assert.Equal(400m, renewal.Value!.Paid);

        // Legacy Expired row still carrying markers: cancel recovers.
        var t2 = Guid.NewGuid();
        _time.Now = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);
        await ActivateAsync(t2, basic, "exp2");
        _tenant.Id = t2;
        var change2 = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var part2 = await SubmitAsync(
            change2.Value!.PendingChangeInvoiceId!.Value, 300m, "exp2-part");
        await VerifyAsync(part2.Id);
        var row2 = await RowAsync(t2);
        row2.Status = SubscriptionStatus.Expired;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _tenant.Id = t2;
        var cancelled = await _service.CancelPendingPlanChangeAsync();
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Message);
        Assert.Null(cancelled.Value!.PendingPlanVersionId);
        Assert.Equal(300m, await HeldCreditAsync(t2));

        // Legacy Expired zero-due: admin accept recovers.
        var tiny = await PublishedPlanAsync("TINY", 1010m);
        var t3 = Guid.NewGuid();
        await ActivateAsync(t3, basic, "exp3");
        _time.Now = _time.Now.AddDays(29);
        _tenant.Id = t3;
        var change3 = await _service.RequestChangeAsync(
            new ChangePlanRequest(tiny, BillingCycle.Monthly));
        Assert.Equal(0m, change3.Value!.PendingChangeAmountDue);
        var row3 = await RowAsync(t3);
        row3.Status = SubscriptionStatus.Expired;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var accepted = await _service.AcceptPendingPlanChangeAsync(
            t3, new AcceptPlanChangeRequest());
        Assert.True(accepted.IsSuccess, accepted.Failure?.Message);
        Assert.Equal(tiny, accepted.Value!.PlanVersionId);
        Assert.Equal(SubscriptionStatus.Expired, accepted.Value.Status);
    }

    // 4 -----------------------------------------------------------------
    [Fact]
    public async Task Trial_upgrade_prorates_over_cycle_and_freezes_trial()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 4000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "trial1", trialDays: 14);
        var row = await RowAsync(tenantId);
        Assert.Equal(SubscriptionStatus.Trialing, row.Status);
        var trialEnd = row.TrialEndsAtUtc!.Value;

        // Day 0 of 14-day trial: diff 3000 x 14/30 = 1400.
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        Assert.Equal(14, change.Value!.PendingChangeDaysLeft);
        Assert.Equal(30, change.Value.PendingChangeDaysInPeriod);
        Assert.Equal(1400m, change.Value.PendingChangeAmountDue);

        _time.Now = _time.Now.AddDays(2);
        var pay = await SubmitAsync(
            change.Value.PendingChangeInvoiceId!.Value, 1400m, "trial1-pay");
        await VerifyAsync(pay.Id);
        row = await RowAsync(tenantId);
        Assert.Equal(pro, row.PlanVersionId);
        Assert.Equal(SubscriptionStatus.Active, row.Status);
        Assert.Null(row.TrialEndsAtUtc);
        Assert.Equal(_time.Now.UtcDateTime, row.TrialEndedAtUtc);
        Assert.Equal(trialEnd, row.CurrentPeriodEndsAtUtc); // renewal kept

        // Suspend/reactivate cannot land back on Trialing.
        Assert.True((await _service.SuspendAsync(tenantId,
            new ChangeSubscriptionRequest("check"))).IsSuccess);
        var back = await _service.ReactivateAsync(tenantId,
            new ChangeSubscriptionRequest("check"));
        Assert.True(back.IsSuccess, back.Failure?.Message);
        Assert.Equal(SubscriptionStatus.Active, back.Value!.Status);
    }

    // 5 -----------------------------------------------------------------
    [Fact]
    public async Task Legacy_full_price_bill_reprices_summary_and_settlement_excess_credit()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "leg1");
        _time.Now = _time.Now.AddDays(15);
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var billId = change.Value!.PendingChangeInvoiceId!.Value;
        Assert.Equal(500m, change.Value.PendingChangeAmountDue);
        // Simulate the pre-policy bill: full target price.
        var bill = await InvoiceAsync(billId);
        bill.Total = 2000m; bill.Subtotal = 2000m;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        // Summary maths cap at the prorated difference.
        _tenant.Id = tenantId;
        var summary = await _service.GetCurrentAsync();
        Assert.Equal(500m, summary.Value!.PendingChangeAmountDue);
        Assert.Equal(500m, summary.Value.PendingChangeAmountOutstanding);

        // Paying the legacy full amount: 500 settles, 1500 excess credit.
        var pay = await SubmitAsync(billId, 2000m, "leg1-pay");
        await VerifyAsync(pay.Id);
        Assert.Equal(pro, (await RowAsync(tenantId)).PlanVersionId);
        Assert.Equal(500m, (await InvoiceAsync(billId)).Total);
        Assert.Equal(1500m, await HeldCreditAsync(tenantId));
    }

    [Fact]
    public async Task Legacy_partpaid_above_prorated_accept_credits_excess()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "leg2");
        _time.Now = _time.Now.AddDays(15); // prorated 500
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var billId = change.Value!.PendingChangeInvoiceId!.Value;
        var bill = await InvoiceAsync(billId);
        bill.Total = 2000m; bill.Subtotal = 2000m;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var part = await SubmitAsync(billId, 800m, "leg2-part");
        // Verify part-pays the legacy bill (800 of 2000) — then
        // reprice-on-settle already applied? Settlement reprices
        // first: 500 allocated, 300 excess, upgrade applies.
        await VerifyAsync(part.Id);
        Assert.Equal(pro, (await RowAsync(tenantId)).PlanVersionId);
        Assert.Equal(300m, await HeldCreditAsync(tenantId));
    }

    // 6 -----------------------------------------------------------------
    [Fact]
    public async Task Subscription_cancel_converts_plan_change_money_incl_awaiting_review()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "can1");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var billId = change.Value!.PendingChangeInvoiceId!.Value;
        var part = await SubmitAsync(billId, 400m, "can1-part");
        await VerifyAsync(part.Id);
        var waiting = await SubmitAsync(billId, 600m, "can1-wait");

        _tenant.Id = tenantId;
        var cancelled = await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: false, Reason: "closing"));
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Message);
        Assert.Null(cancelled.Value!.PendingPlanVersionId);
        Assert.Equal(400m, await HeldCreditAsync(tenantId));
        Assert.Equal(InvoiceStatus.Void, (await InvoiceAsync(billId)).Status);
        _db.ChangeTracker.Clear();
        Assert.Equal(ManualPaymentStatus.Expired,
            (await _db.Payments.IgnoreQueryFilters()
                .SingleAsync(x => x.Id == waiting.Id)).Status);
    }

    [Fact]
    public async Task Lifecycle_cancel_landing_converts_plan_change_money()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "can2");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var part = await SubmitAsync(
            change.Value!.PendingChangeInvoiceId!.Value, 400m, "can2-part");
        await VerifyAsync(part.Id);
        // Legacy scheduled cancellation landing with markers standing.
        var row = await RowAsync(tenantId);
        row.CancelAtUtc = _time.Now.UtcDateTime;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await _service.ProcessDueAsync(50);
        row = await RowAsync(tenantId);
        Assert.Equal(SubscriptionStatus.Cancelled, row.Status);
        Assert.Null(row.PendingPlanVersionId);
        Assert.Equal(400m, await HeldCreditAsync(tenantId));
    }

    // 7 -----------------------------------------------------------------
    [Fact]
    public async Task Early_paid_downgrade_renewal_waits_for_effective_date()
    {
        var pro = await PublishedPlanAsync("PRO", 2000m, branches: 5);
        var basic = await PublishedPlanAsync("BASIC", 1000m, branches: 1);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, pro, "early1");
        var periodEnd = (await RowAsync(tenantId)).CurrentPeriodEndsAtUtc;
        _tenant.Id = tenantId;
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(basic, BillingCycle.Monthly))).IsSuccess);
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Message);
        Assert.Equal(1000m, renewal.Value!.Total);
        var pay = await SubmitAsync(renewal.Value.Id, 1000m, "early1-pay");
        await VerifyAsync(pay.Id);

        // Still Pro, period unmoved, downgrade still pending.
        var row = await RowAsync(tenantId);
        Assert.Equal(pro, row.PlanVersionId);
        Assert.Equal(basic, row.PendingPlanVersionId);
        Assert.Equal(periodEnd, row.CurrentPeriodEndsAtUtc);
        Assert.Equal(5m, await _reader.GetNumericLimitAsync(
            tenantId, KnownEntitlementKeys.StoreMaxBranches));

        // At renewal it applies on the already-paid bill.
        _time.Now = _time.Now.AddDays(31);
        await _service.ProcessDueAsync(50);
        row = await RowAsync(tenantId);
        Assert.Equal(basic, row.PlanVersionId);
        Assert.Equal(1000m, row.AgreedPrice);
        Assert.Equal(SubscriptionStatus.Active, row.Status);
    }

    // 9 -----------------------------------------------------------------
    [Fact]
    public async Task Same_plan_version_change_supersedes_agreement()
    {
        var v1 = await PublishedPlanAsync("SAME", 1000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, v1, "agr1");
        var recorded = await _service.RecordAgreementAsync(tenantId,
            new RecordAgreementRequest(800m, "Agreed 800", "deal"));
        Assert.True(recorded.IsSuccess, recorded.Failure?.Message);
        Assert.Equal(800m, (await RowAsync(tenantId)).AgreedPrice);

        // Publish v2 of the same plan at 2000 and upgrade to it.
        var planId = (await RowAsync(tenantId)).PlanId;
        Assert.True((await _service.CreateNextDraftAsync(planId)).IsSuccess);
        var draft = await _service.UpdateDraftAsync(planId,
            new UpdateDraftPlanRequest("Plan SAME", null, PlanVisibility.Public,
                1, false, 2000m, 20000m, "PKR", 0, 3,
                PlanFixture.Complete(new[]
                {
                    new EntitlementInput("store.digital_menu", true),
                    new EntitlementInput(KnownEntitlementKeys.StoreMaxBranches,
                        NumericValue: 3),
                    new EntitlementInput(
                        KnownEntitlementKeys.StoreMaxEmployeesPerBranch, NumericValue: 5),
                    new EntitlementInput(
                        KnownEntitlementKeys.DeliveryMaxZonesPerBranch, NumericValue: 3),
                })));
        Assert.True(draft.IsSuccess, draft.Failure?.Message);
        var published = await _service.PublishAsync(planId,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Message);
        var v2 = published.Value!.PublishedVersionId!.Value;

        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(v2, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        // diff (2000-800) x 30/30 = 1200
        Assert.Equal(1200m, change.Value!.PendingChangeAmountDue);
        var pay = await SubmitAsync(
            change.Value.PendingChangeInvoiceId!.Value, 1200m, "agr1-pay");
        await VerifyAsync(pay.Id);
        var row = await RowAsync(tenantId);
        Assert.Equal(v2, row.PlanVersionId);
        Assert.Equal(2000m, row.AgreedPrice);
        _db.ChangeTracker.Clear();
        Assert.Equal(AgreementStatus.Superseded,
            (await _db.Agreements.IgnoreQueryFilters()
                .SingleAsync(x => x.TenantId == tenantId)).Status);
        // Renewal bills the new price, not the old agreed 800.
        _tenant.Id = tenantId;
        var renewal = await _service.RenewAsync();
        Assert.Equal(2000m, renewal.Value!.Total);
    }

    // 10 ----------------------------------------------------------------
    [Fact]
    public async Task Grant_credit_refuses_while_payment_pending_and_settled_is_excess_only()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, basic, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Message);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var waiting = await SubmitAsync(invoice.Id, 1000m, "grant1-wait");
        var refused = await _service.GrantCreditAsync(tenantId,
            new GrantCreditRequest(invoice.Id, 500m, "goodwill"));
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.payment_pending", refused.Failure!.Code);

        await VerifyAsync(waiting.Id);
        var periodEnd = (await RowAsync(tenantId)).CurrentPeriodEndsAtUtc;
        // Settled bill: credit is held excess only, nothing moves.
        var granted = await _service.GrantCreditAsync(tenantId,
            new GrantCreditRequest(invoice.Id, 250m, "goodwill"));
        Assert.True(granted.IsSuccess, granted.Failure?.Message);
        Assert.Equal(250m, await HeldCreditAsync(tenantId));
        var row = await RowAsync(tenantId);
        Assert.Equal(periodEnd, row.CurrentPeriodEndsAtUtc);
        Assert.Equal(1000m, (await InvoiceAsync(invoice.Id)).Paid);
        // And it lands on the next bill.
        _tenant.Id = tenantId;
        var renewal = await _service.RenewAsync();
        Assert.Equal(250m, renewal.Value!.Paid);
    }

    // P3 ----------------------------------------------------------------
    [Fact]
    public async Task Zero_due_unavailable_admin_voided_and_scheduled_cancel_gates()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var tiny = await PublishedPlanAsync("TINY", 1010m);

        // Scheduled cancellation blocks requesting a change.
        var t1 = Guid.NewGuid();
        await ActivateAsync(t1, basic, "gate1");
        _tenant.Id = t1;
        Assert.True((await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: true))).IsSuccess);
        var refused = await _service.RequestChangeAsync(
            new ChangePlanRequest(tiny, BillingCycle.Monthly));
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.cancellation_scheduled", refused.Failure!.Code);
        Assert.True((await _service.UndoScheduledCancellationAsync()).IsSuccess);

        // Zero-due target archived before acceptance: accept
        // clears the pending change instead of stranding it.
        _time.Now = _time.Now.AddDays(29);
        _tenant.Id = t1;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(tiny, BillingCycle.Monthly));
        Assert.Equal(0m, change.Value!.PendingChangeAmountDue);
        var tinyPlanId = (await _db.PlanVersions.SingleAsync(x => x.Id == tiny)).PlanId;
        (await _db.Plans.SingleAsync(x => x.Id == tinyPlanId)).Status = PlanStatus.Archived;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var accepted = await _service.AcceptPendingPlanChangeAsync(
            t1, new AcceptPlanChangeRequest());
        Assert.True(accepted.IsSuccess, accepted.Failure?.Message);
        Assert.Null(accepted.Value!.PendingPlanVersionId);
        Assert.Equal(basic, accepted.Value.PlanVersionId);

        // Admin-voided upgrade bill withdraws the pending change.
        _time.Now = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var t2 = Guid.NewGuid();
        await ActivateAsync(t2, basic, "gate2");
        _tenant.Id = t2;
        var change2 = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var voided = await _service.VoidInvoiceAsync(t2,
            change2.Value!.PendingChangeInvoiceId!.Value,
            new VoidInvoiceRequest("wrong bill"));
        Assert.True(voided.IsSuccess, voided.Failure?.Message);
        Assert.Null((await RowAsync(t2)).PendingPlanVersionId);
        // And the shop can request again.
        _tenant.Id = t2;
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly))).IsSuccess);
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId)
        {
            var previous = Id; Id = tenantId;
            return new Restore(this, previous);
        }
        private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable
        {
            public void Dispose() => tenant.Id = previous;
        }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
