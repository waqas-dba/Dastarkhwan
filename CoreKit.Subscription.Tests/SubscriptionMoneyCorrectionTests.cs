using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Domain;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;
using CoreKit.Subscription.Tests.Support;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// MVP-05 money corrections: partial/overpayment settlement (no more
/// exact-amount-only refusal), void invoice/payment, credit, refund
/// record, extend paid period — platform-admin only, reason required,
/// append-only correction rows + audit with before/after facts.
/// </summary>
public sealed class SubscriptionMoneyCorrectionTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly Guid _actor = Guid.NewGuid();
    private readonly TransientSaveInterceptor _saveFailure = new();

    public SubscriptionMoneyCorrectionTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection)
                .AddInterceptors(_saveFailure)
                .ReplaceService<IExecutionStrategyFactory, RetryOnceStrategyFactory>()
                .Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private Guid TenantId => _tenant.Id!.Value;

    private async Task<InvoiceDto> OpenInvoiceAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.max_employees_per_branch", "Staff limit", null, EntitlementType.Numeric, "users")))).IsSuccess);
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(null, "Plan Correction", null,
            PlanVisibility.Public, 1, false, 1000m, 10000m, "PKR", 0, 3,
            PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true), new EntitlementInput("store.max_employees_per_branch", NumericValue: 10) })));
        Assert.True(created.IsSuccess, created.Failure?.Code);
        var published = await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Code);
        _tenant.Id = Guid.NewGuid();
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, published.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess, requested.Failure?.Code);
        return (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
    }

    private async Task<ManualPaymentDto> SubmitAsync(InvoiceDto invoice, decimal amount, string reference)
    {
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", reference, _time.Now.UtcDateTime, amount, null,
            $"key-{reference}", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess, submitted.Failure?.Code);
        return submitted.Value!;
    }

    [Fact]
    public async Task Partial_payment_settles_part_then_remainder_activates()
    {
        var invoice = await OpenInvoiceAsync();
        var part = await SubmitAsync(invoice, 400m, "PART-1");
        var pending = (await _service.ListPendingPaymentsAsync(1, 10)).Items.Single();
        Assert.Equal(1000m, pending.InvoiceOutstanding);
        Assert.Contains("Part payment", pending.NextStep);

        var verified = await _service.VerifyPaymentAsync(part.Id, true, new VerifyManualPaymentRequest());
        Assert.True(verified.IsSuccess, verified.Failure?.Code);
        var afterPart = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.Equal(400m, afterPart.Paid);
        Assert.Equal(600m, afterPart.Outstanding);
        Assert.NotEqual(InvoiceStatus.Paid, afterPart.Status);
        Assert.NotEqual(SubscriptionStatus.Active,
            (await _service.GetCurrentAsync()).Value!.Status);

        var rest = await SubmitAsync(invoice, 600m, "PART-2");
        Assert.True((await _service.VerifyPaymentAsync(rest.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        var settled = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.Equal(InvoiceStatus.Paid, settled.Status);
        Assert.Equal(SubscriptionStatus.Active, (await _service.GetCurrentAsync()).Value!.Status);
    }

    [Fact]
    public async Task Overpayment_settles_and_records_excess_as_credit()
    {
        var invoice = await OpenInvoiceAsync();
        var over = await SubmitAsync(invoice, 1250m, "OVER-1");
        var pending = (await _service.ListPendingPaymentsAsync(1, 10)).Items.Single();
        Assert.Contains("extra as tenant credit", pending.NextStep);
        Assert.True((await _service.VerifyPaymentAsync(over.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        var settled = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.Equal(1000m, settled.Paid);
        Assert.Equal(InvoiceStatus.Paid, settled.Status);
        var corrections = await _service.ListMoneyCorrectionsAsync(TenantId, 1, 10);
        var credit = Assert.Single(corrections.Items);
        Assert.Equal(MoneyCorrectionKind.OverpaymentCredit, credit.Kind);
        Assert.Equal(250m, credit.Amount);
        Assert.Equal(_actor, credit.ActorId);
    }

    [Fact]
    public async Task Void_invoice_rejects_waiting_payment_with_reason_and_audits()
    {
        var invoice = await OpenInvoiceAsync();
        var waiting = await SubmitAsync(invoice, 1000m, "VOID-INV-1");
        var noReason = await _service.VoidInvoiceAsync(TenantId, invoice.Id, new VoidInvoiceRequest("  "));
        Assert.False(noReason.IsSuccess);

        var voided = await _service.VoidInvoiceAsync(TenantId, invoice.Id,
            new VoidInvoiceRequest("Wrong plan was chosen."));
        Assert.True(voided.IsSuccess, voided.Failure?.Code);
        Assert.Equal(MoneyCorrectionKind.VoidInvoice, voided.Value!.Kind);
        Assert.Contains("status Issued", voided.Value.Before);
        Assert.Contains("status Void", voided.Value.After);
        var payment = await _db.Payments.IgnoreQueryFilters().SingleAsync(x => x.Id == waiting.Id);
        Assert.Equal(ManualPaymentStatus.Rejected, payment.Status);
        Assert.Contains("cancelled by the platform", payment.RejectionReason);
        Assert.True(await _db.AuditLogs.IgnoreQueryFilters()
            .AnyAsync(x => x.Operation == "invoice.voided"));
    }

    [Fact]
    public async Task Credit_refund_void_payment_and_extend_paid_period()
    {
        var invoice = await OpenInvoiceAsync();
        // Credit settles part, cash settles the rest and activates.
        var credit = await _service.GrantCreditAsync(TenantId,
            new GrantCreditRequest(invoice.Id, 300m, "Goodwill for the outage."));
        Assert.True(credit.IsSuccess, credit.Failure?.Code);
        Assert.Equal(300m, (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single().Paid);
        var tooMuch = await _service.GrantCreditAsync(TenantId,
            new GrantCreditRequest(invoice.Id, 701m, "Too much."));
        Assert.False(tooMuch.IsSuccess);

        var cash = await _service.RecordCashPaymentAsync(TenantId,
            new RecordCashPaymentRequest(invoice.Id, 700m, "Counter cash"));
        Assert.True(cash.IsSuccess, cash.Failure?.Code);
        var active = (await _service.GetCurrentAsync()).Value!;
        Assert.Equal(SubscriptionStatus.Active, active.Status);
        var oldEnd = active.CurrentPeriodEndsAtUtc!.Value;

        var extended = await _service.ExtendPaidPeriodAsync(TenantId,
            new ExtendPaidPeriodRequest(10, "Paid for the wrong period."));
        Assert.True(extended.IsSuccess, extended.Failure?.Code);
        Assert.Equal(oldEnd.AddDays(10),
            (await _service.GetCurrentAsync()).Value!.CurrentPeriodEndsAtUtc);

        // Refund part of the cash payment: bill reopens, recorded + audited.
        var refund = await _service.RecordRefundAsync(cash.Value!.Id,
            new RecordRefundRequest(200m, "Duplicate proof; handed back."));
        Assert.True(refund.IsSuccess, refund.Failure?.Code);
        var reopened = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.Equal(800m, reopened.Paid);
        Assert.NotEqual(InvoiceStatus.Paid, reopened.Status);
        var overRefund = await _service.RecordRefundAsync(cash.Value.Id,
            new RecordRefundRequest(501m, "Too much."));
        Assert.False(overRefund.IsSuccess);

        // Void the credit payment: its allocation comes off the bill.
        var creditPayment = (await _service.ListTenantPaymentsForPlatformAsync(TenantId, 1, 10))
            .Items.Single(p => p.Method == "Credit");
        var voided = await _service.VoidPaymentAsync(creditPayment.Id,
            new VoidPaymentRequest("Credit was granted in error."));
        Assert.True(voided.IsSuccess, voided.Failure?.Code);
        Assert.Equal(300m, voided.Value!.Amount);
        Assert.Equal(500m, (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single().Paid);

        var history = await _service.ListMoneyCorrectionsAsync(TenantId, 1, 20);
        // Newest-first in production; the fixed test clock makes every
        // row same-tick, so assert the set here.
        Assert.Equal(
            new[]
            {
                MoneyCorrectionKind.VoidPayment, MoneyCorrectionKind.Credit,
                MoneyCorrectionKind.Refund, MoneyCorrectionKind.ExtendPaidPeriod,
            },
            history.Items.Select(x => x.Kind).OrderBy(k => k).ToArray());
        Assert.All(history.Items, x => Assert.False(string.IsNullOrWhiteSpace(x.Reason)));
    }

    // P2: exact-full cash replay is Approved-only. After the recorded
    // payment is voided the bill reopens, and re-recording the same
    // amount must record a NEW payment — never a false success
    // returning the voided row while nothing is paid.
    [Fact]
    public async Task Cash_rerecorded_after_void_records_new_payment_not_false_success()
    {
        var invoice = await OpenInvoiceAsync();
        var first = await _service.RecordCashPaymentAsync(TenantId,
            new RecordCashPaymentRequest(invoice.Id, 1000m, "Counter cash"));
        Assert.True(first.IsSuccess, first.Failure?.Code);
        // While it stands Approved, the exact retry replays it.
        var replay = await _service.RecordCashPaymentAsync(TenantId,
            new RecordCashPaymentRequest(invoice.Id, 1000m, "Counter cash"));
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(first.Value!.Id, replay.Value!.Id);

        var voided = await _service.VoidPaymentAsync(first.Value.Id,
            new VoidPaymentRequest("Recorded against the wrong shop."));
        Assert.True(voided.IsSuccess, voided.Failure?.Code);
        Assert.Equal(0m, (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single().Paid);

        var second = await _service.RecordCashPaymentAsync(TenantId,
            new RecordCashPaymentRequest(invoice.Id, 1000m, "Counter cash, corrected"));
        Assert.True(second.IsSuccess, second.Failure?.Code);
        Assert.NotEqual(first.Value.Id, second.Value!.Id);
        Assert.Equal(ManualPaymentStatus.Approved, second.Value.Status);
        var settled = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.Equal(1000m, settled.Paid);
        Assert.Equal(InvoiceStatus.Paid, settled.Status);
        var payments = await _db.Payments.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(2, payments.Count);
        Assert.Single(payments, x => x.Status == ManualPaymentStatus.Voided);
        Assert.Single(payments, x => x.Status == ManualPaymentStatus.Approved);

        // A retry of the re-recording replays the new payment; no
        // third row appears.
        var secondReplay = await _service.RecordCashPaymentAsync(TenantId,
            new RecordCashPaymentRequest(invoice.Id, 1000m, "Counter cash, corrected"));
        Assert.True(secondReplay.IsSuccess, secondReplay.Failure?.Code);
        Assert.Equal(second.Value.Id, secondReplay.Value!.Id);
        Assert.Equal(2, await _db.Payments.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task Suspended_subscription_pending_payment_names_next_step()
    {
        var invoice = await OpenInvoiceAsync();
        var cash = await _service.RecordCashPaymentAsync(TenantId,
            new RecordCashPaymentRequest(invoice.Id, 1000m));
        Assert.True(cash.IsSuccess, cash.Failure?.Code);
        Assert.True((await _service.SuspendAsync(TenantId,
            new ChangeSubscriptionRequest("Check"))).IsSuccess);
        // A renewal bill issued before suspension, paid in full by tenant.
        var subId = (await _db.Subscriptions.IgnoreQueryFilters().SingleAsync()).Id;
        var now = _time.Now.UtcDateTime;
        var renewal = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = TenantId, SubscriptionId = subId,
            Number = "INV-SUSP-1", OperationKey = "test-susp-1", Purpose = "Renewal",
            IssuedAtUtc = now, DueAtUtc = now.AddDays(7),
            PeriodStartUtc = now, PeriodEndUtc = now.AddMonths(1),
            Currency = "PKR", Subtotal = 1000m, Total = 1000m, Paid = 0m,
            Status = InvoiceStatus.Issued,
        };
        _db.Invoices.Add(renewal);
        await _db.SaveChangesAsync();
        var renewalDto = (await _service.ListTenantInvoicesAsync(1, 10)).Items
            .Single(i => i.Id == renewal.Id);
        var payment = await SubmitAsync(renewalDto, 1000m, "SUSP-1");
        var pending = (await _service.ListPendingPaymentsAsync(1, 10)).Items
            .Single(p => p.Id == payment.Id);
        Assert.Equal(SubscriptionStatus.Suspended, pending.SubscriptionStatus);
        Assert.Contains("reactivate it first", pending.NextStep);
        var verify = await _service.VerifyPaymentAsync(payment.Id, true,
            new VerifyManualPaymentRequest());
        Assert.False(verify.IsSuccess);
        Assert.Contains("payment stays waiting", verify.Failure!.Message);
        // Still pending — not stuck, not silently approved. Clear the
        // tracker so the assert reads the persisted row, not the
        // in-context mutation from the refused verify.
        _db.ChangeTracker.Clear();
        Assert.Equal(ManualPaymentStatus.PendingReview,
            (await _db.Payments.IgnoreQueryFilters().SingleAsync(x => x.Id == payment.Id)).Status);
    }

    // ---- Must-fix 2: overpayment credit balance lifecycle ----

    private async Task<ManualPaymentDto> OverpayAsync(InvoiceDto invoice, decimal amount, string reference)
    {
        var payment = await SubmitAsync(invoice, amount, reference);
        Assert.True((await _service.VerifyPaymentAsync(payment.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        return payment;
    }

    [Fact]
    public async Task Overpayment_credit_applies_to_next_invoice_and_remainder_activates()
    {
        var invoice = await OpenInvoiceAsync();
        await OverpayAsync(invoice, 1250m, "OVER-NEXT-1");

        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Code);
        Assert.Equal(250m, renewal.Value!.Paid);
        Assert.Equal(750m, renewal.Value.Outstanding);
        Assert.NotEqual(InvoiceStatus.Paid, renewal.Value.Status);
        var applied = Assert.Single((await _service.ListMoneyCorrectionsAsync(TenantId, 1, 20)).Items,
            x => x.Kind == MoneyCorrectionKind.CreditApplied);
        Assert.Equal(250m, applied.Amount);
        Assert.Equal(renewal.Value.Id, applied.InvoiceId);

        var rest = await SubmitAsync(renewal.Value, 750m, "OVER-NEXT-2");
        Assert.True((await _service.VerifyPaymentAsync(rest.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        var settled = (await _service.ListTenantInvoicesAsync(1, 10)).Items
            .Single(i => i.Id == renewal.Value.Id);
        Assert.Equal(InvoiceStatus.Paid, settled.Status);
        Assert.Equal(SubscriptionStatus.Active, (await _service.GetCurrentAsync()).Value!.Status);
    }

    [Fact]
    public async Task Overpayment_credit_fully_covering_next_invoice_activates_and_spends_once()
    {
        var invoice = await OpenInvoiceAsync();
        await OverpayAsync(invoice, 2000m, "OVER-FULL-1");

        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Code);
        Assert.Equal(1000m, renewal.Value!.Paid);
        Assert.Equal(InvoiceStatus.Paid, renewal.Value.Status);
        var current = (await _service.GetCurrentAsync()).Value!;
        Assert.Equal(SubscriptionStatus.Active, current.Status);
        Assert.Equal(renewal.Value.PeriodEndUtc, current.CurrentPeriodEndsAtUtc);
        Assert.Equal(renewal.Value.PeriodStartUtc,
            (await _db.Subscriptions.IgnoreQueryFilters().SingleAsync()).CurrentPeriodStartsAtUtc);

        // Balance spent exactly once: the following bill owes in full.
        var next = await _service.RenewAsync();
        Assert.True(next.IsSuccess, next.Failure?.Code);
        Assert.Equal(0m, next.Value!.Paid);
        Assert.Equal(1000m, next.Value.Outstanding);
    }

    [Fact]
    public async Task Excess_is_refundable_first_without_reopening_settled_bill()
    {
        var invoice = await OpenInvoiceAsync();
        var over = await OverpayAsync(invoice, 1250m, "OVER-REF-1");

        var refund = await _service.RecordRefundAsync(over.Id,
            new RecordRefundRequest(250m, "Extra handed back."));
        Assert.True(refund.IsSuccess, refund.Failure?.Code);
        var settled = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        Assert.Equal(1000m, settled.Paid);
        Assert.Equal(InvoiceStatus.Paid, settled.Status);
        Assert.Contains((await _service.ListMoneyCorrectionsAsync(TenantId, 1, 20)).Items,
            x => x.Kind == MoneyCorrectionKind.CreditRefunded && x.Amount == 250m);

        // Excess exhausted: the next refund reopens the bill, and the
        // balance no longer applies to a later invoice.
        Assert.True((await _service.RecordRefundAsync(over.Id,
            new RecordRefundRequest(100m, "Part handed back too."))).IsSuccess);
        Assert.Equal(900m, (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single().Paid);
        var tooMuch = await _service.RecordRefundAsync(over.Id,
            new RecordRefundRequest(901m, "Too much."));
        Assert.False(tooMuch.IsSuccess);
    }

    [Fact]
    public async Task Credit_payment_is_not_refundable_void_instead()
    {
        var invoice = await OpenInvoiceAsync();
        Assert.True((await _service.GrantCreditAsync(TenantId,
            new GrantCreditRequest(invoice.Id, 300m, "Goodwill."))).IsSuccess);
        var creditPayment = (await _service.ListTenantPaymentsForPlatformAsync(TenantId, 1, 10))
            .Items.Single(p => p.Method == "Credit");

        var refund = await _service.RecordRefundAsync(creditPayment.Id,
            new RecordRefundRequest(300m, "Hand it back."));
        Assert.False(refund.IsSuccess);
        Assert.Equal("subscription.credit_not_refundable", refund.Failure!.Code);
        Assert.Contains("Cancel (void)", refund.Failure.Message);
        Assert.Equal(300m, (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single().Paid);

        var voided = await _service.VoidPaymentAsync(creditPayment.Id,
            new VoidPaymentRequest("Credit granted in error."));
        Assert.True(voided.IsSuccess, voided.Failure?.Code);
        Assert.Equal(0m, (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single().Paid);
    }

    [Fact]
    public async Task Void_payment_reverses_unspent_excess()
    {
        var invoice = await OpenInvoiceAsync();
        var over = await OverpayAsync(invoice, 1250m, "OVER-VOID-1");

        var voided = await _service.VoidPaymentAsync(over.Id,
            new VoidPaymentRequest("Proof was for another business."));
        Assert.True(voided.IsSuccess, voided.Failure?.Code);
        Assert.Equal(1250m, voided.Value!.Amount);
        Assert.Equal(0m, (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single().Paid);
        Assert.Contains((await _service.ListMoneyCorrectionsAsync(TenantId, 1, 20)).Items,
            x => x.Kind == MoneyCorrectionKind.CreditReversed && x.Amount == 250m);

        // Balance gone: the next invoice gets no credit.
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Code);
        Assert.Equal(0m, renewal.Value!.Paid);
    }

    [Fact]
    public async Task Void_payment_claws_back_applied_excess_from_later_invoice()
    {
        var invoice = await OpenInvoiceAsync();
        var over = await OverpayAsync(invoice, 1250m, "OVER-CLAW-1");
        var renewal = await _service.RenewAsync();
        Assert.Equal(250m, renewal.Value!.Paid);

        var voided = await _service.VoidPaymentAsync(over.Id,
            new VoidPaymentRequest("Proof was forged."));
        Assert.True(voided.IsSuccess, voided.Failure?.Code);
        Assert.Equal(1250m, voided.Value!.Amount);
        var invoices = (await _service.ListTenantInvoicesAsync(1, 10)).Items;
        Assert.Equal(0m, invoices.Single(i => i.Id == invoice.Id).Paid);
        var reopened = invoices.Single(i => i.Id == renewal.Value.Id);
        Assert.Equal(0m, reopened.Paid);
        Assert.Equal(1000m, reopened.Outstanding);
        Assert.Contains((await _service.ListMoneyCorrectionsAsync(TenantId, 1, 20)).Items,
            x => x.Kind == MoneyCorrectionKind.CreditClawedBack && x.Amount == 250m
                && x.InvoiceId == renewal.Value.Id);
    }

    [Fact]
    public async Task Void_invoice_with_applied_credit_restores_balance_for_reissue()
    {
        var invoice = await OpenInvoiceAsync();
        await OverpayAsync(invoice, 1250m, "OVER-RESTORE-1");
        var renewal = await _service.RenewAsync();
        Assert.Equal(250m, renewal.Value!.Paid);

        var voided = await _service.VoidInvoiceAsync(TenantId, renewal.Value.Id,
            new VoidInvoiceRequest("Wrong renewal bill."));
        Assert.True(voided.IsSuccess, voided.Failure?.Code);
        Assert.Contains((await _service.ListMoneyCorrectionsAsync(TenantId, 1, 20)).Items,
            x => x.Kind == MoneyCorrectionKind.CreditRestored && x.Amount == 250m);

        var reissued = await _service.RenewAsync();
        Assert.True(reissued.IsSuccess, reissued.Failure?.Code);
        Assert.NotEqual(renewal.Value.Id, reissued.Value!.Id);
        Assert.Equal(250m, reissued.Value.Paid);
        Assert.Equal(750m, reissued.Value.Outstanding);
    }

    // ---- Must-fix 3: correction retry tracker discipline ----

    [Fact]
    public async Task Correction_replayed_by_retrying_strategy_applies_exactly_once()
    {
        var invoice = await OpenInvoiceAsync();
        // First save of the correction fails transiently; the execution
        // strategy replays the whole correction body.
        _saveFailure.FailNextSave = true;
        var credit = await _service.GrantCreditAsync(TenantId,
            new GrantCreditRequest(invoice.Id, 300m, "Goodwill."));
        Assert.True(credit.IsSuccess, credit.Failure?.Code);
        Assert.Equal(1, _saveFailure.Failures);
        // Exactly once: not double credit, one payment, one correction.
        Assert.Equal(300m, (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single().Paid);
        Assert.Single((await _service.ListTenantPaymentsForPlatformAsync(TenantId, 1, 10)).Items,
            p => p.Method == "Credit");
        Assert.Single((await _service.ListMoneyCorrectionsAsync(TenantId, 1, 20)).Items,
            x => x.Kind == MoneyCorrectionKind.Credit);
    }

    [Fact]
    public async Task Refused_correction_leaves_nothing_staged_for_a_later_save()
    {
        var invoice = await OpenInvoiceAsync();
        Assert.True((await _service.RecordCashPaymentAsync(TenantId,
            new RecordCashPaymentRequest(invoice.Id, 1000m))).IsSuccess);
        Assert.True((await _service.SuspendAsync(TenantId,
            new ChangeSubscriptionRequest("Check"))).IsSuccess);
        var subId = (await _db.Subscriptions.IgnoreQueryFilters().SingleAsync()).Id;
        var now = _time.Now.UtcDateTime;
        var renewal = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = TenantId, SubscriptionId = subId,
            Number = "INV-REFUSED-1", OperationKey = "test-refused-1", Purpose = "Renewal",
            IssuedAtUtc = now, DueAtUtc = now.AddDays(7),
            PeriodStartUtc = now, PeriodEndUtc = now.AddMonths(1),
            Currency = "PKR", Subtotal = 1000m, Total = 1000m, Paid = 0m,
            Status = InvoiceStatus.Issued,
        };
        _db.Invoices.Add(renewal);
        await _db.SaveChangesAsync();

        // Full credit on a suspended subscription is refused at
        // settlement AFTER the credit payment was staged.
        var refused = await _service.GrantCreditAsync(TenantId,
            new GrantCreditRequest(renewal.Id, 1000m, "Goodwill."));
        Assert.False(refused.IsSuccess);
        // A later save on the same context must not commit the refusal.
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.False(await _db.Payments.IgnoreQueryFilters().AnyAsync(p => p.Method == "Credit"));
        Assert.Equal(0m, (await _db.Invoices.IgnoreQueryFilters()
            .SingleAsync(i => i.Id == renewal.Id)).Paid);
        Assert.False(await _db.MoneyCorrections.IgnoreQueryFilters()
            .AnyAsync(x => x.Kind == MoneyCorrectionKind.Credit));
    }

    /// <summary>Throws a transient marker from the next save while armed.</summary>
    private sealed class TransientSaveInterceptor : SaveChangesInterceptor
    {
        public bool FailNextSave { get; set; }
        public int Failures { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (FailNextSave)
            {
                FailNextSave = false;
                Failures++;
                throw new TransientSaveException();
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class TransientSaveException : Exception;

    /// <summary>Execution strategy that replays the operation once on
    /// the transient marker — the EnableRetryOnFailure shape.</summary>
    private sealed class RetryOnceStrategyFactory : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new RetryOnceStrategy();

        private sealed class RetryOnceStrategy : IExecutionStrategy
        {
            public bool RetriesOnFailure => true;

            public TResult Execute<TState, TResult>(TState state,
                Func<DbContext, TState, TResult> operation,
                Func<DbContext, TState, ExecutionResult<TResult>>? verifySucceeded)
            {
                try { return operation(null!, state); }
                catch (TransientSaveException) { return operation(null!, state); }
            }

            public async Task<TResult> ExecuteAsync<TState, TResult>(TState state,
                Func<DbContext, TState, CancellationToken, Task<TResult>> operation,
                Func<DbContext, TState, CancellationToken, Task<ExecutionResult<TResult>>>? verifySucceeded,
                CancellationToken cancellationToken = default)
            {
                try { return await operation(null!, state, cancellationToken); }
                catch (TransientSaveException) { return await operation(null!, state, cancellationToken); }
            }
        }
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId) { var previous = Id; Id = tenantId; return new Restore(this, previous); }
        private sealed class Restore(TestTenant tenant, Guid? previous) : IDisposable { public void Dispose() => tenant.Id = previous; }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
