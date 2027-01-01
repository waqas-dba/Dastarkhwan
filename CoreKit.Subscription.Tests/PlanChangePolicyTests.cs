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
/// Plan-change policy 2027-01-01: upgrade bills only the prorated
/// difference for the days left (nearest Rs. 10), the current plan
/// keeps working while pending, the new plan starts on verified
/// full payment (or admin acceptance when nothing is due),
/// part-payments credit toward the bill, overpayment credits the
/// next bill, cancel/renewal-expiry convert verified money to
/// account credit, and downgrade applies at renewal with impact
/// facts and no auto-deletion.
/// </summary>
public sealed class PlanChangePolicyTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly SubscriptionEntitlementReader _reader;
    private readonly FakeUsage _usage = new();

    public PlanChangePolicyTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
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
        public int MaxEmployees = 0;
        public int MaxZones = 0;
        public Task<SubscriptionUsageDto?> GetUsageAsync(
            Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<SubscriptionUsageDto?>(
                new SubscriptionUsageDto(ActiveBranches, false, false, false,
                    false, false, MaxEmployeesOnBranch: MaxEmployees,
                    MaxZonesOnBranch: MaxZones));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private async Task<Guid> PublishedPlanAsync(
        string code, decimal monthly, decimal? annual = null,
        decimal branches = 3, decimal employees = 5, decimal zones = 3)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(
            code, $"Plan {code}", null, PlanVisibility.Public, 1, false,
            monthly, annual ?? monthly * 10, "PKR", 0, 3,
            PlanFixture.Complete(new[]
            {
                new EntitlementInput("store.digital_menu", true),
                new EntitlementInput(KnownEntitlementKeys.StoreMaxBranches, NumericValue: branches),
                new EntitlementInput(KnownEntitlementKeys.StoreMaxEmployeesPerBranch, NumericValue: employees),
                new EntitlementInput(KnownEntitlementKeys.DeliveryMaxZonesPerBranch, NumericValue: zones),
            })));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        var published = await _service.PublishAsync(created.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Message);
        return published.Value!.PublishedVersionId!.Value;
    }

    private async Task ActivateAsync(Guid tenantId, Guid versionId, string key,
        BillingCycle cycle = BillingCycle.Monthly)
    {
        _tenant.Id = tenantId;
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, versionId, cycle, TrialDays: 0));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Message);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        if (invoice.Total > 0)
        {
            var payment = await SubmitAsync(invoice.Id, invoice.Total, key);
            Assert.True((await _service.VerifyPaymentAsync(payment.Id, true,
                new VerifyManualPaymentRequest())).IsSuccess);
        }
        _db.ChangeTracker.Clear();
    }

    private async Task<ManualPaymentDto> SubmitAsync(
        Guid invoiceId, decimal amount, string key, string? reference = null)
    {
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoiceId, "BankTransfer", reference ?? $"REF-{key}",
            _time.Now.UtcDateTime, amount, null, key,
            SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess, payment.Failure?.Message);
        return payment.Value!;
    }

    private async Task<TenantSubscription> RowAsync(Guid tenantId)
    {
        _db.ChangeTracker.Clear();
        return await _db.Subscriptions.IgnoreQueryFilters()
            .SingleAsync(x => x.TenantId == tenantId);
    }

    // ---------------- proration ----------------

    [Fact]
    public async Task Mid_cycle_upgrade_bills_only_difference_for_days_left_rounded_to_10()
    {
        var basic = await PublishedPlanAsync("BASIC", 2000m);
        var pro = await PublishedPlanAsync("PRO", 5000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "pro1");
        var renewal = (await RowAsync(tenantId)).CurrentPeriodEndsAtUtc;

        _time.Now = _time.Now.AddDays(15); // 15 of 30 days left
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        // (5000-2000) x 15/30 = 1500.
        Assert.Equal(2000m, change.Value!.PendingChangeCurrentPrice);
        Assert.Equal(5000m, change.Value.PendingChangeNewPrice);
        Assert.Equal(15, change.Value.PendingChangeDaysLeft);
        Assert.Equal(30, change.Value.PendingChangeDaysInPeriod);
        Assert.Equal(1500m, change.Value.PendingChangeAmountDue);
        Assert.Equal(renewal, change.Value.CurrentPeriodEndsAtUtc);
        Assert.False(change.Value.OperationsRestricted);
        // Current plan untouched and working.
        Assert.Equal(basic, change.Value.PlanVersionId);
        Assert.True(await _reader.HasFeatureAsync(tenantId, "store.digital_menu"));
        Assert.True((await _service.GetOperationsEntitledAsync()).Value!.IsEntitled);

        // Verified full difference: Pro starts, full price at renewal.
        var payment = await SubmitAsync(
            change.Value.PendingChangeInvoiceId!.Value, 1500m, "pro1-pay");
        Assert.StartsWith("PAY-", payment.SubmissionReference);
        Assert.True((await _service.VerifyPaymentAsync(payment.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        var after = await RowAsync(tenantId);
        Assert.Equal(pro, after.PlanVersionId);
        Assert.Equal(5000m, after.AgreedPrice);
        Assert.Equal(renewal, after.CurrentPeriodEndsAtUtc);
    }

    [Fact]
    public async Task Proration_rounds_nearest_10_and_annual_uses_same_formula()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m, annual: 10000m);
        var pro = await PublishedPlanAsync("PRO", 2000m, annual: 20000m);

        // Monthly, 1 day left: 1000 x 1/30 = 33.33 -> Rs. 30.
        var monthlyTenant = Guid.NewGuid();
        await ActivateAsync(monthlyTenant, basic, "round1");
        _time.Now = _time.Now.AddDays(29);
        _tenant.Id = monthlyTenant;
        var monthly = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(monthly.IsSuccess, monthly.Failure?.Message);
        Assert.Equal(1, monthly.Value!.PendingChangeDaysLeft);
        Assert.Equal(30m, monthly.Value.PendingChangeAmountDue);

        // Annual, half the year left: 10000 x 182/365 = 4986 -> 4990.
        var annualTenant = Guid.NewGuid();
        await ActivateAsync(annualTenant, basic, "round2", BillingCycle.Annual);
        _time.Now = _time.Now.AddDays(183);
        _tenant.Id = annualTenant;
        var annual = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Annual));
        Assert.True(annual.IsSuccess, annual.Failure?.Message);
        Assert.Equal(365, annual.Value!.PendingChangeDaysInPeriod);
        Assert.Equal(182, annual.Value.PendingChangeDaysLeft);
        Assert.Equal(4990m, annual.Value.PendingChangeAmountDue);
    }

    [Fact]
    public async Task Free_to_paid_prorates_from_zero()
    {
        var free = await PublishedPlanAsync("FREE", 0m);
        var pro = await PublishedPlanAsync("PRO", 3000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, free, "free1");
        _time.Now = _time.Now.AddDays(10); // 20 of 30 left
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        Assert.Equal(0m, change.Value!.PendingChangeCurrentPrice);
        Assert.Equal(2000m, change.Value.PendingChangeAmountDue);
    }

    // ---------------- part / over / correction ----------------

    [Fact]
    public async Task Part_payment_credits_toward_bill_and_never_activates_until_full()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "part1");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var billId = change.Value!.PendingChangeInvoiceId!.Value;
        Assert.Equal(1000m, change.Value.PendingChangeAmountDue);

        // Ask-for-corrected-details: reject with merchant-visible
        // reason; request stays pending, resubmit-as-new works.
        var wrong = await SubmitAsync(billId, 400m, "part1-wrong");
        Assert.True((await _service.VerifyPaymentAsync(wrong.Id, false,
            new VerifyManualPaymentRequest("Reference does not match"))).IsSuccess);
        var rejected = (await _service.ListTenantPaymentsAsync(1, 10)).Items
            .Single(x => x.Id == wrong.Id);
        Assert.Equal("Reference does not match", rejected.RejectionReason);
        Assert.Equal(pro, (await RowAsync(tenantId)).PendingPlanVersionId);
        Assert.Equal(basic, (await RowAsync(tenantId)).PlanVersionId);

        // Corrected part-payment (same reference released by rejection).
        _tenant.Id = tenantId;
        var part = await SubmitAsync(billId, 400m, "part1-a", "REF-part1-wrong");
        Assert.True((await _service.VerifyPaymentAsync(part.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        var mid = await _service.GetCurrentAsync();
        Assert.Equal(basic, mid.Value!.PlanVersionId); // not active yet
        Assert.Equal(400m, mid.Value.PendingChangeAmountPaid);
        Assert.Equal(600m, mid.Value.PendingChangeAmountOutstanding);
        Assert.True(await _reader.HasFeatureAsync(tenantId, "store.digital_menu"));

        // Balance verified: activates. Double-verify replays safely.
        var rest = await SubmitAsync(billId, 600m, "part1-b");
        Assert.True((await _service.VerifyPaymentAsync(rest.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(rest.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        var after = await RowAsync(tenantId);
        Assert.Equal(pro, after.PlanVersionId);
        Assert.Equal(2000m, after.AgreedPrice);
        Assert.Null(after.PendingPlanVersionId);
    }

    [Fact]
    public async Task Overpayment_excess_credits_next_bill()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "over1");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var payment = await SubmitAsync(
            change.Value!.PendingChangeInvoiceId!.Value, 1300m, "over1-pay");
        Assert.True((await _service.VerifyPaymentAsync(payment.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        Assert.Equal(pro, (await RowAsync(tenantId)).PlanVersionId);

        _tenant.Id = tenantId;
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Message);
        Assert.Equal(2000m, renewal.Value!.Total); // full new price
        Assert.Equal(300m, renewal.Value.Paid);    // excess applied
        Assert.Equal(1700m, renewal.Value.Outstanding);
    }

    [Fact]
    public async Task Double_submit_same_key_replays_one_payment()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "idem1");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var billId = change.Value!.PendingChangeInvoiceId!.Value;
        var first = await SubmitAsync(billId, 1000m, "idem1-pay");
        var replay = await SubmitAsync(billId, 1000m, "idem1-pay");
        Assert.Equal(first.Id, replay.Id);
        Assert.Equal(first.SubmissionReference, replay.SubmissionReference);
    }

    // ---------------- cancel / expire ----------------

    [Fact]
    public async Task Cancel_with_verified_part_payment_converts_it_to_credit()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "cancel1");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var billId = change.Value!.PendingChangeInvoiceId!.Value;
        var part = await SubmitAsync(billId, 400m, "cancel1-pay");
        Assert.True((await _service.VerifyPaymentAsync(part.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);

        _tenant.Id = tenantId;
        var cancelled = await _service.CancelPendingPlanChangeAsync();
        Assert.True(cancelled.IsSuccess, cancelled.Failure?.Message);
        Assert.Null(cancelled.Value!.PendingPlanVersionId);
        Assert.Equal(basic, cancelled.Value.PlanVersionId);
        _db.ChangeTracker.Clear();
        Assert.Equal(InvoiceStatus.Void, (await _db.Invoices.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == billId)).Status);
        Assert.Equal(400m, await _db.MoneyCorrections.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId
                && x.Kind == MoneyCorrectionKind.OverpaymentCredit)
            .SumAsync(x => x.Amount));
        Assert.True(await _db.AuditLogs.IgnoreQueryFilters().AnyAsync(x =>
            x.TenantId == tenantId
            && x.Operation == "subscription.plan_change_cancelled"
            && x.Reason != null && x.Reason.Contains("held as credit")));

        // Credit lands on the next (renewal) bill.
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Message);
        Assert.Equal(1000m, renewal.Value!.Total);
        Assert.Equal(400m, renewal.Value.Paid);
    }

    [Fact]
    public async Task Expiry_at_renewal_converts_verified_part_to_credit_on_renewal_bill()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "expire1");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        var part = await SubmitAsync(
            change.Value!.PendingChangeInvoiceId!.Value, 400m, "expire1-pay");
        Assert.True((await _service.VerifyPaymentAsync(part.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);

        _time.Now = _time.Now.AddDays(31);
        await _service.ProcessDueAsync(50);
        var after = await RowAsync(tenantId);
        Assert.Equal(basic, after.PlanVersionId);
        Assert.Null(after.PendingPlanVersionId);
        var renewalBill = await _db.Invoices.IgnoreQueryFilters()
            .Where(x => x.SubscriptionId == after.Id && x.Purpose == "Renewal")
            .SingleAsync();
        Assert.Equal(1000m, renewalBill.Total); // old plan renewal
        Assert.Equal(400m, renewalBill.Paid);   // part-payment credit applied
    }

    // ---------------- zero due / admin accept ----------------

    [Fact]
    public async Task Zero_due_upgrade_waits_for_admin_acceptance()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 1100m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "zero1");
        _time.Now = _time.Now.AddDays(29); // 100 x 1/30 = 3.33 -> 0
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        Assert.Equal(0m, change.Value!.PendingChangeAmountDue);
        Assert.True(change.Value.PendingChangeAwaitingAdminAcceptance);
        Assert.Equal(basic, change.Value.PlanVersionId); // not yet

        // Tenant-side caller cannot accept their own upgrade.
        var tenantSide = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowed: new[]
            {
                SubscriptionPermissionNames.Manage,
                SubscriptionPermissionNames.SubmitPayment,
            }));
        var refused = await tenantSide.AcceptPendingPlanChangeAsync(
            tenantId, new AcceptPlanChangeRequest());
        Assert.False(refused.IsSuccess);
        Assert.Equal(403, refused.Failure!.HttpStatus);

        var accepted = await _service.AcceptPendingPlanChangeAsync(
            tenantId, new AcceptPlanChangeRequest("nothing due"));
        Assert.True(accepted.IsSuccess, accepted.Failure?.Message);
        Assert.Equal(pro, accepted.Value!.PlanVersionId);
        Assert.Equal(1100m, accepted.Value.AgreedPrice);
        Assert.Null(accepted.Value.PendingPlanVersionId);
        Assert.True(await _db.AuditLogs.IgnoreQueryFilters().AnyAsync(x =>
            x.TenantId == tenantId
            && x.Operation == "subscription.plan_change_accepted"));

        // Double-accept: plain conflict, nothing re-applies.
        var again = await _service.AcceptPendingPlanChangeAsync(
            tenantId, new AcceptPlanChangeRequest());
        Assert.False(again.IsSuccess);
        Assert.Equal("subscription.no_pending_change", again.Failure!.Code);
        Assert.Equal(pro, (await RowAsync(tenantId)).PlanVersionId);
    }

    [Fact]
    public async Task Admin_acceptance_never_substitutes_for_outstanding_payment()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "accept1");
        _tenant.Id = tenantId;
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly))).IsSuccess);

        var refused = await _service.AcceptPendingPlanChangeAsync(
            tenantId, new AcceptPlanChangeRequest());
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.plan_change_payment_outstanding",
            refused.Failure!.Code);
        var row = await RowAsync(tenantId);
        Assert.Equal(basic, row.PlanVersionId);
        Assert.Equal(pro, row.PendingPlanVersionId);
    }

    [Fact]
    public async Task Renewal_instant_request_refuses_pay_renew_first_then_change()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "renewday1");
        _time.Now = _time.Now.AddDays(30); // exactly the renewal instant
        _tenant.Id = tenantId;
        // No zero-due renewal-instant path: it double-charged
        // beside the renewal bill. Refuse plainly, change nothing.
        var refused = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.transition", refused.Failure!.Code);
        Assert.Contains("Pay the renewal bill", refused.Failure.Message);
        Assert.Null((await RowAsync(tenantId)).PendingPlanVersionId);

        await _service.ProcessDueAsync(50);
        var after = await RowAsync(tenantId);
        Assert.Equal(basic, after.PlanVersionId);
        var renewalBill = await _db.Invoices.IgnoreQueryFilters()
            .Where(x => x.SubscriptionId == after.Id && x.Purpose == "Renewal")
            .SingleAsync();
        Assert.Equal(1000m, renewalBill.Total); // current plan renewal

        // Pay it, then the upgrade prices the full difference
        // for the new 30-day period — charged once, not twice.
        _tenant.Id = tenantId;
        var pay = await SubmitAsync(renewalBill.Id, 1000m, "renewday1-pay");
        Assert.True((await _service.VerifyPaymentAsync(pay.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        Assert.Equal(30, change.Value!.PendingChangeDaysLeft);
        Assert.Equal(1000m, change.Value.PendingChangeAmountDue);
    }

    // ---------------- downgrade ----------------

    [Fact]
    public async Task Downgrade_impact_shows_over_limit_and_applies_at_renewal_without_deleting()
    {
        var pro = await PublishedPlanAsync("PRO", 2000m,
            branches: 5, employees: 5, zones: 3);
        var basic = await PublishedPlanAsync("BASIC", 1000m,
            branches: 1, employees: 2, zones: 1);
        _usage.ActiveBranches = 3;
        _usage.MaxEmployees = 4;
        _usage.MaxZones = 2;
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, pro, "down1");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(basic, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        Assert.Equal(PendingChangeKinds.Downgrade, change.Value!.PendingChangeKind);
        Assert.Equal(0m, change.Value.PendingChangeAmountDue);
        Assert.Equal(pro, change.Value.PlanVersionId); // until renewal
        var impact = change.Value.PendingChangeImpact!;
        Assert.Equal(3, impact.Count);
        Assert.All(impact, x => Assert.True(x.OverLimit, x.FeatureKey));
        Assert.Equal(3m, impact.Single(x =>
            x.FeatureKey == KnownEntitlementKeys.StoreMaxBranches).CurrentUsage);
        Assert.Equal(1m, impact.Single(x =>
            x.FeatureKey == KnownEntitlementKeys.StoreMaxBranches).NewLimit);
        Assert.Contains("Nothing will be deleted",
            string.Join(" ", change.Value.PlanChangeWarnings ?? []));

        // Cancel pending downgrade, then re-request and let it apply.
        Assert.True((await _service.CancelPendingPlanChangeAsync()).IsSuccess);
        Assert.Null((await RowAsync(tenantId)).PendingPlanVersionId);
        _tenant.Id = tenantId;
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(basic, BillingCycle.Monthly))).IsSuccess);
        _time.Now = _time.Now.AddDays(31);
        await _service.ProcessDueAsync(50);
        var after = await RowAsync(tenantId);
        Assert.Equal(basic, after.PlanVersionId);
        Assert.Equal(1000m, after.AgreedPrice);
        // New limits answer now (additions over them are refused by
        // the Store/Delivery gates); excess usage was not deleted
        // by Subscription — it has no branch rows to delete.
        _time.Now = _time.Now.AddDays(-31);
        Assert.Equal(1m, await _reader.GetNumericLimitAsync(
            tenantId, KnownEntitlementKeys.StoreMaxBranches));
    }

    // ---------------- roles / isolation ----------------

    [Fact]
    public async Task Staff_without_owner_permissions_cannot_request_pay_cancel_or_accept()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "roles1");
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        var billId = change.Value!.PendingChangeInvoiceId!.Value;

        // Branch-manager/cashier shape: no subscription permissions.
        var staff = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker());
        Assert.Equal(403, (await staff.RequestChangeAsync(
            new ChangePlanRequest(basic, BillingCycle.Monthly))).Failure!.HttpStatus);
        Assert.Equal(403, (await staff.CancelPendingPlanChangeAsync())
            .Failure!.HttpStatus);
        Assert.Equal(403, (await staff.SubmitPaymentAsync(
            new SubmitManualPaymentRequest(billId, "BankTransfer", "REF-roles",
                _time.Now.UtcDateTime, 1000m, null, "roles-pay",
                SenderName: "Test Sender", SenderMobile: "03001234567")))
            .Failure!.HttpStatus);
        Assert.Equal(403, (await staff.AcceptPendingPlanChangeAsync(
            tenantId, new AcceptPlanChangeRequest())).Failure!.HttpStatus);
        Assert.Equal(403, (await staff.VerifyPaymentAsync(
            Guid.NewGuid(), true, new VerifyManualPaymentRequest()))
            .Failure!.HttpStatus);

        // Nothing moved; another tenant sees no pending change.
        var row = await RowAsync(tenantId);
        Assert.Equal(pro, row.PendingPlanVersionId);
        var otherTenant = Guid.NewGuid();
        await ActivateAsync(otherTenant, basic, "roles2");
        _tenant.Id = otherTenant;
        Assert.Equal("subscription.no_pending_change",
            (await _service.CancelPendingPlanChangeAsync()).Failure!.Code);
        Assert.Equal(pro, (await RowAsync(tenantId)).PendingPlanVersionId);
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
