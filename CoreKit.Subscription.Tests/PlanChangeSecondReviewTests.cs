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
/// Second independent-review fixes: (P1) a plan change after
/// the period ended (grace/PastDue, incl. the exact renewal
/// instant) refuses pay/renew-first instead of double-charging
/// beside the renewal bill or downgrading a cycle early, and
/// lifecycle/Renew honour a future PendingChangeAtUtc;
/// (P3) a future-period PlanChange renewal bill is never the
/// scoped upgrade bill — legacy reprice, admin accept, summary
/// and cancel all leave it standing at its renewal price.
/// Branch bypass (P2) lives in Store tests.
/// </summary>
public sealed class PlanChangeSecondReviewTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new()
        { Now = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;

    public PlanChangeSecondReviewTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private async Task<Guid> PublishedPlanAsync(string code, decimal monthly)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(
            code, $"Plan {code}", null, PlanVisibility.Public, 1, false,
            monthly, monthly * 10, "PKR", 0, 3,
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
        Assert.True(created.IsSuccess, created.Failure?.Message);
        var published = await _service.PublishAsync(created.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Message);
        return published.Value!.PublishedVersionId!.Value;
    }

    private async Task ActivateAsync(Guid tenantId, Guid versionId, string key)
    {
        _tenant.Id = tenantId;
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, versionId, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Message);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        if (invoice.Total > 0)
        {
            var payment = await SubmitAsync(invoice.Id, invoice.Total, key);
            await VerifyAsync(payment.Id);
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

    // P1 ----------------------------------------------------------------
    [Fact]
    public async Task Period_ended_in_grace_and_pastdue_refuses_change_until_renewal_paid()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var lite = await PublishedPlanAsync("LITE", 500m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, basic, "grace1");

        // Period ended yesterday, grace (3d) still running, sweep
        // has not run: upgrade AND downgrade refuse plainly.
        _time.Now = _time.Now.AddDays(31);
        _tenant.Id = tenantId;
        foreach (var target in new[] { pro, lite })
        {
            var refused = await _service.RequestChangeAsync(
                new ChangePlanRequest(target, BillingCycle.Monthly));
            Assert.False(refused.IsSuccess);
            Assert.Equal("subscription.transition", refused.Failure!.Code);
            Assert.Contains("Pay the renewal bill", refused.Failure.Message);
        }
        var row = await RowAsync(tenantId);
        Assert.Null(row.PendingPlanVersionId);
        Assert.Equal(1, await _db.Invoices.IgnoreQueryFilters()
            .CountAsync(x => x.SubscriptionId == row.Id));

        // Renewing issues the renewal bill but does not move the
        // period until it is paid: still refused beside it.
        _tenant.Id = tenantId;
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Message);
        Assert.Equal(1000m, renewal.Value!.Total);
        var stillRefused = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.False(stillRefused.IsSuccess);
        Assert.Contains("Pay the renewal bill", stillRefused.Failure!.Message);

        // Pay the renewal, then the change prices off the NEW
        // period only: 29 of 30 days left, diff 1000 -> 970.
        // No double charge: initial 1000 + renewal 1000 + 970.
        var pay = await SubmitAsync(renewal.Value.Id, 1000m, "grace1-renew");
        await VerifyAsync(pay.Id);
        _tenant.Id = tenantId;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        Assert.Equal(29, change.Value!.PendingChangeDaysLeft);
        Assert.Equal(970m, change.Value.PendingChangeAmountDue);
        _db.ChangeTracker.Clear();
        Assert.Equal(2970m, await _db.Invoices.IgnoreQueryFilters()
            .Where(x => x.SubscriptionId == row.Id
                && x.Status != InvoiceStatus.Void)
            .SumAsync(x => x.Total));
    }

    [Fact]
    public async Task Future_pending_change_date_is_honoured_by_renew_and_lifecycle()
    {
        var pro = await PublishedPlanAsync("PRO", 2000m);
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var tenantId = Guid.NewGuid();
        await ActivateAsync(tenantId, pro, "honour1");
        var periodEnd = (await RowAsync(tenantId)).CurrentPeriodEndsAtUtc!.Value;
        _tenant.Id = tenantId;
        Assert.True((await _service.RequestChangeAsync(
            new ChangePlanRequest(basic, BillingCycle.Monthly))).IsSuccess);
        // Legacy PastDue scheduling dated the downgrade a cycle
        // out: it must not price or apply at the nearer renewal.
        var row = await RowAsync(tenantId);
        row.PendingChangeAtUtc = periodEnd.AddDays(30);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        // Renew prices the CURRENT plan for the nearer period.
        _tenant.Id = tenantId;
        var renewal = await _service.RenewAsync();
        Assert.True(renewal.IsSuccess, renewal.Failure?.Message);
        Assert.Equal(2000m, renewal.Value!.Total);
        Assert.Equal("Renewal", renewal.Value.Purpose);
        Assert.Equal(basic, (await RowAsync(tenantId)).PendingPlanVersionId);

        // Lifecycle rollover likewise keeps Pro + the pending change.
        _time.Now = _time.Now.AddDays(31);
        await _service.ProcessDueAsync(50);
        row = await RowAsync(tenantId);
        Assert.Equal(pro, row.PlanVersionId);
        Assert.Equal(basic, row.PendingPlanVersionId);
        Assert.Equal(periodEnd, row.CurrentPeriodStartsAtUtc);

        // Paying that renewal does not downgrade early either.
        var pay = await SubmitAsync(renewal.Value.Id, 2000m, "honour1-pay");
        await VerifyAsync(pay.Id);
        row = await RowAsync(tenantId);
        Assert.Equal(pro, row.PlanVersionId);
        Assert.Equal(basic, row.PendingPlanVersionId);

        // At its own date the downgrade applies and bills Basic.
        _time.Now = _time.Now.AddDays(30);
        await _service.ProcessDueAsync(50);
        row = await RowAsync(tenantId);
        Assert.Equal(basic, row.PlanVersionId);
        Assert.Equal(1000m, row.AgreedPrice);
        Assert.Null(row.PendingPlanVersionId);
        var downgradeBill = await _db.Invoices.IgnoreQueryFilters()
            .SingleAsync(x => x.SubscriptionId == row.Id
                && x.Purpose == "PlanChange");
        Assert.Equal(1000m, downgradeBill.Total);
        Assert.Equal(periodEnd.AddDays(30), downgradeBill.PeriodStartUtc);
    }

    // P3 ----------------------------------------------------------------
    private async Task<SubscriptionInvoice> SeedFutureRenewalBillAsync(
        TenantSubscription row, Guid tenantId)
    {
        var periodEnd = row.CurrentPeriodEndsAtUtc!.Value;
        var future = new SubscriptionInvoice
        {
            Id = Guid.NewGuid(), TenantId = tenantId, SubscriptionId = row.Id,
            Number = $"INV-FUTURE-{Guid.NewGuid():N}",
            OperationKey = $"cycle:{row.Id:N}:{periodEnd.Ticks}",
            Purpose = "PlanChange",
            IssuedAtUtc = _time.Now.UtcDateTime.AddMinutes(1),
            DueAtUtc = periodEnd.AddDays(3), PeriodStartUtc = periodEnd,
            PeriodEndUtc = periodEnd.AddDays(30), Currency = "PKR",
            Subtotal = 2000m, Total = 2000m, Paid = 0m,
            Status = InvoiceStatus.Issued,
        };
        _db.Invoices.Add(future);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return future;
    }

    [Fact]
    public async Task Future_planchange_renewal_bill_is_never_repriced_or_accepted_as_upgrade()
    {
        var basic = await PublishedPlanAsync("BASIC", 1000m);
        var tiny = await PublishedPlanAsync("TINY", 1010m);
        var pro = await PublishedPlanAsync("PRO", 2000m);

        // Accept leg: zero-due upgrade beside a later-issued
        // future-period PlanChange renewal bill at full price.
        var t1 = Guid.NewGuid();
        await ActivateAsync(t1, basic, "scope1");
        _time.Now = _time.Now.AddDays(29);
        _tenant.Id = t1;
        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(tiny, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Message);
        Assert.Equal(0m, change.Value!.PendingChangeAmountDue);
        var upgradeBillId = change.Value.PendingChangeInvoiceId!.Value;
        var future = await SeedFutureRenewalBillAsync(await RowAsync(t1), t1);

        // Summary names the scoped upgrade bill, not the future one.
        _tenant.Id = t1;
        var summary = await _service.GetCurrentAsync();
        Assert.Equal(upgradeBillId, summary.Value!.PendingChangeInvoiceId);
        Assert.Equal(0m, summary.Value.PendingChangeAmountDue);
        Assert.True(summary.Value.PendingChangeAwaitingAdminAcceptance);

        var accepted = await _service.AcceptPendingPlanChangeAsync(
            t1, new AcceptPlanChangeRequest());
        Assert.True(accepted.IsSuccess, accepted.Failure?.Message);
        Assert.Equal(tiny, accepted.Value!.PlanVersionId);
        // The future renewal bill was not repriced to the
        // prorated difference (which would have zeroed it).
        var futureAfter = await InvoiceAsync(future.Id);
        Assert.Equal(2000m, futureAfter.Total);
        Assert.Equal(InvoiceStatus.Issued, futureAfter.Status);
        Assert.Equal(0m, (await InvoiceAsync(upgradeBillId)).Total);

        // Cancel leg: cancelling an upgrade withdraws only its
        // scoped bill; the future renewal bill stands.
        var t2 = Guid.NewGuid();
        await ActivateAsync(t2, basic, "scope2");
        _tenant.Id = t2;
        var change2 = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change2.IsSuccess, change2.Failure?.Message);
        var future2 = await SeedFutureRenewalBillAsync(await RowAsync(t2), t2);
        _tenant.Id = t2;
        Assert.True((await _service.CancelPendingPlanChangeAsync()).IsSuccess);
        Assert.Equal(InvoiceStatus.Void,
            (await InvoiceAsync(change2.Value!.PendingChangeInvoiceId!.Value)).Status);
        var future2After = await InvoiceAsync(future2.Id);
        Assert.Equal(2000m, future2After.Total);
        Assert.Equal(InvoiceStatus.Issued, future2After.Status);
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
