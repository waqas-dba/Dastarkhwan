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
/// Audit remediation 2026-12-12 regression tests: B-02 (plan-change
/// overwrite guard), B-03 (sweep finalises suspended cancellation),
/// B-07 (effective status), B-08 (archived/inactive publish), B-12
/// (draft invoice not payable), B-13 (assign start bounds), B-14
/// (invoice line names the billed plan).
/// </summary>
public sealed class AuditRemediationSubscriptionTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly Guid _actor = Guid.NewGuid();

    public AuditRemediationSubscriptionTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Second_plan_change_is_refused_one_pending_maximum()
    {
        var (basic, pro, max) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "audit-b02-void");
        var change = await _service.RequestChangeAsync(new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess);
        // Renewal refuses beside a pending upgrade; the prorated
        // difference bill (full cycle left: 2000-1000) is the bill.
        var renew = await _service.RenewAsync();
        Assert.False(renew.IsSuccess);
        Assert.Equal("subscription.plan_change_pending", renew.Failure!.Code);
        var preIssued = await _service.GetTenantInvoiceAsync(
            change.Value!.PendingChangeInvoiceId!.Value);
        Assert.True(preIssued.IsSuccess);
        Assert.Equal(1000m, preIssued.Value!.Total);
        // B-14: the line names the billed (Pro) plan, not the outgoing Basic.
        Assert.Contains("Plan PRO", preIssued.Value.Lines.Single().Description);

        // D-175 owner extension: ONE pending change maximum — a
        // second request is a plain conflict, never an overwrite.
        // The Pro upgrade bill stays payable exactly as issued.
        var overwritten = await _service.RequestChangeAsync(new ChangePlanRequest(max, BillingCycle.Monthly));
        Assert.False(overwritten.IsSuccess);
        Assert.Equal("subscription.plan_change_pending", overwritten.Failure!.Code);
        Assert.Equal(409, overwritten.Failure.HttpStatus);
        _db.ChangeTracker.Clear();
        var standing = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == preIssued.Value.Id);
        Assert.Equal(InvoiceStatus.Issued, standing.Status);
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(pro, row.PendingPlanVersionId);
    }

    [Fact]
    public async Task Second_plan_change_is_refused_even_when_first_bill_is_paid()
    {
        var (basic, pro, max) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "audit-b02-paid");
        var change = await _service.RequestChangeAsync(new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess);
        var preIssued = await _service.GetTenantInvoiceAsync(
            change.Value!.PendingChangeInvoiceId!.Value);
        Assert.True(preIssued.IsSuccess);
        // Paid-but-unapplied (direct row edit: settlement would normally
        // apply the change, so this is the unpublished-target state).
        var invoice = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == preIssued.Value!.Id);
        invoice.Status = InvoiceStatus.Paid;
        invoice.Paid = invoice.Total;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var result = await _service.RequestChangeAsync(new ChangePlanRequest(max, BillingCycle.Monthly));

        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.plan_change_pending", result.Failure!.Code);
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(pro, row.PendingPlanVersionId);
    }

    [Fact]
    public async Task Second_plan_change_is_refused_while_payment_is_under_review()
    {
        var (basic, pro, max) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "audit-b02-pending");
        var change = await _service.RequestChangeAsync(new ChangePlanRequest(pro, BillingCycle.Monthly));
        Assert.True(change.IsSuccess);
        var preIssued = await _service.GetTenantInvoiceAsync(
            change.Value!.PendingChangeInvoiceId!.Value);
        Assert.True(preIssued.IsSuccess);
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            preIssued.Value!.Id, "BankTransfer", "REF-audit-b02-pending-2",
            _time.Now.UtcDateTime, preIssued.Value.Total, null, "audit-b02-pending-2", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess);

        var result = await _service.RequestChangeAsync(new ChangePlanRequest(max, BillingCycle.Monthly));

        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.plan_change_pending", result.Failure!.Code);
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(pro, row.PendingPlanVersionId);
    }

    [Fact]
    public async Task Sweep_finalises_a_scheduled_cancellation_on_a_suspended_subscription()
    {
        var (basic, _, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "audit-b03");
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        row.Status = SubscriptionStatus.Suspended;
        row.CancelAtUtc = _time.Now.UtcDateTime.AddHours(-1);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var processed = await _service.ProcessDueAsync(50);

        Assert.Equal(1, processed);
        var after = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(SubscriptionStatus.Cancelled, after.Status);
    }

    [Fact]
    public async Task Summary_reports_effective_status_past_period_and_grace_end()
    {
        var (basic, _, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        await ActivatePaidSubscriptionAsync(tenantId, basic, "audit-b07");
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        // Period ended 10 days ago; grace is 3 days — entitlement reality
        // is Expired while the stored status still says Active.
        row.CurrentPeriodEndsAtUtc = _time.Now.UtcDateTime.AddDays(-10);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var current = await _service.GetCurrentAsync();

        Assert.True(current.IsSuccess);
        Assert.Equal(SubscriptionStatus.Active, current.Value!.Status);
        Assert.Equal(SubscriptionStatus.Expired, current.Value.EffectiveStatus);
    }

    [Fact]
    public async Task Publishing_an_archived_plan_is_refused_and_inactive_stays_paused()
    {
        await CreateFeatureAsync();
        var archived = await CreatePlanAsync("ARCH", 1000m);
        Assert.True((await _service.PublishAsync(archived, new PublishPlanRequest(_time.Now.UtcDateTime))).IsSuccess);
        Assert.True((await _service.CreateNextDraftAsync(archived)).IsSuccess);
        Assert.True((await _service.SetPlanStatusAsync(archived, PlanStatus.Archived)).IsSuccess);

        var publishArchived = await _service.PublishAsync(archived, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.False(publishArchived.IsSuccess);
        Assert.Equal("subscription.plan_archived", publishArchived.Failure!.Code);
        var draftArchived = await _service.CreateNextDraftAsync(archived);
        Assert.False(draftArchived.IsSuccess);

        var paused = await CreatePlanAsync("PAUSED", 1000m);
        Assert.True((await _service.PublishAsync(paused, new PublishPlanRequest(_time.Now.UtcDateTime))).IsSuccess);
        Assert.True((await _service.SetPlanStatusAsync(paused, PlanStatus.Inactive)).IsSuccess);
        Assert.True((await _service.CreateNextDraftAsync(paused)).IsSuccess);
        var published = await _service.PublishAsync(paused, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Code);
        Assert.Equal(PlanStatus.Inactive, published.Value!.Status);
        Assert.Equal(2, published.Value.PublishedVersionNumber);
    }

    [Fact]
    public async Task Draft_invoice_is_not_payable()
    {
        var (basic, _, _) = await CreatePlansAsync();
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, basic, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var row = await _db.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == invoice.Id);
        row.Status = InvoiceStatus.Draft;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", "REF-audit-b12", _time.Now.UtcDateTime,
            invoice.Total, null, "audit-b12", SenderName: "Test Sender", SenderMobile: "03001234567"));

        Assert.False(payment.IsSuccess);
        Assert.Equal("subscription.invoice_settled", payment.Failure!.Code);
    }

    [Fact]
    public async Task Assign_with_far_past_or_future_start_is_refused()
    {
        var (basic, _, _) = await CreatePlansAsync();
        var future = await _service.AssignAsync(new AssignSubscriptionRequest(
            Guid.NewGuid(), basic, BillingCycle.Monthly,
            StartsAtUtc: _time.Now.UtcDateTime.AddYears(5)));
        Assert.False(future.IsSuccess);
        Assert.Equal("subscription.validation", future.Failure!.Code);

        var past = await _service.AssignAsync(new AssignSubscriptionRequest(
            Guid.NewGuid(), basic, BillingCycle.Monthly,
            StartsAtUtc: _time.Now.UtcDateTime.AddYears(-5)));
        Assert.False(past.IsSuccess);
        Assert.Equal("subscription.validation", past.Failure!.Code);
    }

    // ---------------- helpers ----------------

    private async Task CreateFeatureAsync()
        => Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);

    private async Task<(Guid Basic, Guid Pro, Guid Max)> CreatePlansAsync()
    {
        await CreateFeatureAsync();
        return (await CreatePublishedPlanAsync("BASIC", 1000m),
                await CreatePublishedPlanAsync("PRO", 2000m),
                await CreatePublishedPlanAsync("MAX", 3000m));
    }

    private async Task<Guid> CreatePlanAsync(string code, decimal monthlyPrice)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null,
            PlanVisibility.Public, 1, false, monthlyPrice, monthlyPrice * 10, "PKR", 0, 3,
            PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true) })));
        Assert.True(created.IsSuccess, created.Failure?.Code);
        return created.Value!.Id;
    }

    private async Task<Guid> CreatePublishedPlanAsync(string code, decimal monthlyPrice)
    {
        var planId = await CreatePlanAsync(code, monthlyPrice);
        var published = await _service.PublishAsync(planId, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Code);
        return published.Value!.PublishedVersionId!.Value;
    }

    private async Task ActivatePaidSubscriptionAsync(Guid tenantId, Guid planVersionId, string key)
    {
        _tenant.Id = tenantId;
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, planVersionId, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess, requested.Failure?.Code);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", $"REF-{key}", _time.Now.UtcDateTime, invoice.Total, null, key, SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess, payment.Failure?.Code);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId) { var previous = Id; Id = tenantId; return new Restore(this, previous); }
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
