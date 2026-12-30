using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Subscription.Tests.Support;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// D-101 (DATA-03): the write side of the entitlement-cache standard. Every
/// Subscription operation that changes a tenant's effective entitlement must
/// raise <see cref="IEntitlementChangeNotifier"/> exactly once, AFTER its
/// mutation has committed, with the right scope — and operations that change
/// no current tenant's entitlement (plan publish) must not raise it at all.
/// The harness mirrors SubscriptionServiceTests (same context, actor and
/// allow-all checker) with a recording notifier wired into the service's
/// optional notifier port; each fact isolates its operation by clearing the
/// recording after setup, so "exactly once" is asserted, not approximated.
/// </summary>
public sealed class SubscriptionEntitlementNotificationTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly RecordingNotifier _notifier = new();
    private readonly SubscriptionService _service;

    public SubscriptionEntitlementNotificationTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        var accessor = new TestHttpContextAccessor(Guid.NewGuid());
        _service = new SubscriptionService(_db, _tenant, accessor, _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true), entitlementChanges: _notifier);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Assign_notifies_the_tenant_exactly_once()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("NOTIFYASSIGN");
        _notifier.Clear();

        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(tenantId,
            plan.PublishedVersionId!.Value, BillingCycle.Monthly));

        Assert.True(assigned.IsSuccess);
        Assert.Equal(new[] { tenantId }, _notifier.TenantNotifications);
    }

    [Fact]
    public async Task Plan_request_notifies_the_tenant_exactly_once()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("NOTIFYREQUEST");
        _tenant.Id = Guid.NewGuid();
        _notifier.Clear();

        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));

        Assert.True(requested.IsSuccess);
        Assert.Equal(new[] { _tenant.Id.Value }, _notifier.TenantNotifications);
    }

    [Fact]
    public async Task Set_overrides_notifies_the_tenant_exactly_once()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("NOTIFYOVERRIDE");
        var tenantId = Guid.NewGuid();
        Assert.True((await _service.AssignAsync(new AssignSubscriptionRequest(tenantId,
            plan.PublishedVersionId!.Value, BillingCycle.Monthly))).IsSuccess);
        _notifier.Clear();

        var updated = await _service.SetOverridesAsync(tenantId,
            new[] { new EntitlementInput("store.max_employees_per_branch", NumericValue: 25) },
            new ChangeSubscriptionRequest("operator"));

        Assert.True(updated.IsSuccess);
        Assert.Equal(new[] { tenantId }, _notifier.TenantNotifications);
    }

    [Fact]
    public async Task Suspend_notifies_the_tenant_exactly_once()
    {
        var tenantId = await AssignActiveTenantAsync("NOTIFYSUSPEND");
        _notifier.Clear();

        var suspended = await _service.SuspendAsync(tenantId, new ChangeSubscriptionRequest("operator"));

        Assert.True(suspended.IsSuccess);
        Assert.Equal(new[] { tenantId }, _notifier.TenantNotifications);
    }

    [Fact]
    public async Task Reactivate_notifies_the_tenant_exactly_once()
    {
        var tenantId = await AssignActiveTenantAsync("NOTIFYREACTIVATE");
        Assert.True((await _service.SuspendAsync(tenantId, new ChangeSubscriptionRequest("operator"))).IsSuccess);
        _notifier.Clear();

        var reactivated = await _service.ReactivateAsync(tenantId, new ChangeSubscriptionRequest("operator"));

        Assert.True(reactivated.IsSuccess);
        Assert.Equal(new[] { tenantId }, _notifier.TenantNotifications);
    }

    [Fact]
    public async Task Cancellation_request_notifies_the_tenant_exactly_once()
    {
        var tenantId = await AssignActiveTenantAsync("NOTIFYCANCEL");
        _tenant.Id = tenantId;
        _notifier.Clear();

        var cancelled = await _service.RequestCancellationAsync(
            new CancelSubscriptionRequest(AtPeriodEnd: false, "tenant request"));

        Assert.True(cancelled.IsSuccess);
        Assert.Equal(new[] { tenantId }, _notifier.TenantNotifications);
    }

    [Fact]
    public async Task Trial_extension_notifies_the_tenant_exactly_once()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("NOTIFYTRIAL", trialDays: 5);
        _tenant.Id = Guid.NewGuid();
        // MVP-18: trial is opt-in — request it explicitly.
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 5));
        Assert.True(requested.IsSuccess);
        Assert.Equal(SubscriptionStatus.Trialing, requested.Value!.Status);
        _notifier.Clear();

        var extended = await _service.ExtendTrialAsync(_tenant.Id.Value, 3, new ChangeSubscriptionRequest("operator"));

        Assert.True(extended.IsSuccess);
        Assert.Equal(new[] { _tenant.Id.Value }, _notifier.TenantNotifications);
    }

    [Fact]
    public async Task Grace_extension_notifies_the_tenant_exactly_once()
    {
        var tenantId = await AssignActiveTenantAsync("NOTIFYGRACE");
        _notifier.Clear();

        var extended = await _service.ExtendGracePeriodAsync(tenantId,
            new ExtendGracePeriodRequest(5, "More time to pay."));

        Assert.True(extended.IsSuccess);
        Assert.Equal(new[] { tenantId }, _notifier.TenantNotifications);
    }

    [Fact]
    public async Task Cash_settlement_notifies_the_tenant_exactly_once()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("NOTIFYCASH");
        _tenant.Id = Guid.NewGuid();
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        _notifier.Clear();

        // The recorder settles through SettleApprovedPaymentAsync and commits
        // inside its own transaction; the signal fires at that commit point.
        var recorded = await _service.RecordCashPaymentAsync(_tenant.Id.Value,
            new RecordCashPaymentRequest(invoice.Id, invoice.Total));

        Assert.True(recorded.IsSuccess);
        Assert.Equal(new[] { _tenant.Id.Value }, _notifier.TenantNotifications);
    }

    [Fact]
    public async Task Verify_approval_notifies_the_tenant_exactly_once()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("NOTIFYVERIFY");
        _tenant.Id = Guid.NewGuid();
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "TXN-VERIFY-001", _time.Now.UtcDateTime, invoice.Total, "Paid", "verify-key", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);
        Assert.Equal(ManualPaymentStatus.PendingReview, submitted.Value!.Status);
        _notifier.Clear();

        // The verify path settles through the same SettleApprovedPaymentAsync
        // as cash recording but owns its own transaction, so it signals at its
        // own commit point (D-101 review fix-up: this seam is pinned
        // separately because only the cash seam was covered before).
        var verified = await _service.VerifyPaymentAsync(submitted.Value.Id, approve: true,
            new VerifyManualPaymentRequest("checked"));

        Assert.True(verified.IsSuccess);
        Assert.Equal(ManualPaymentStatus.Approved, verified.Value!.Status);
        Assert.Equal(new[] { _tenant.Id.Value }, _notifier.TenantNotifications);
        Assert.Empty(_notifier.FeatureNotifications);
    }

    [Fact]
    public async Task Verify_rejection_fires_no_notification()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("NOTIFYREJECT");
        _tenant.Id = Guid.NewGuid();
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, plan.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "TXN-REJECT-001", _time.Now.UtcDateTime, invoice.Total, "Paid", "reject-verify-key", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);
        _notifier.Clear();

        // A rejection settles nothing and changes no entitlement, so the
        // verify path must not signal in either scope.
        var rejected = await _service.VerifyPaymentAsync(submitted.Value!.Id, approve: false,
            new VerifyManualPaymentRequest("Reference does not match the bank statement."));

        Assert.True(rejected.IsSuccess);
        Assert.Equal(ManualPaymentStatus.Rejected, rejected.Value!.Status);
        Assert.Empty(_notifier.TenantNotifications);
        Assert.Empty(_notifier.FeatureNotifications);
    }

    [Fact]
    public async Task Lifecycle_transition_notifies_the_affected_tenant_exactly_once()
    {
        var tenantId = await AssignActiveTenantAsync("NOTIFYLIFECYCLE");
        _notifier.Clear();

        // The free plan's period ends 30 days after assignment; the sweep rolls
        // it into the next period — a committed lifecycle transition.
        _time.Now = _time.Now.AddDays(31);
        var processed = await _service.ProcessDueAsync(50);

        Assert.True(processed > 0);
        Assert.Equal(new[] { tenantId }, _notifier.TenantNotifications);
    }

    [Fact]
    public async Task Plan_publish_fires_no_notification()
    {
        await AddFeaturesAsync();
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest("NOTIFYPUBLISH", "Publish silence", null,
            PlanVisibility.Public, 1, false, 1000m, 10000m, "PKR", 0, 3,
            PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true), new EntitlementInput("store.max_employees_per_branch", NumericValue: 10) })));
        Assert.True(created.IsSuccess);
        _notifier.Clear();

        var published = await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));

        // Publishing changes what FUTURE subscriptions resolve; no current
        // tenant's entitlement moves (renewals and settlements re-resolve at
        // their own seams), so neither scope may fire.
        Assert.True(published.IsSuccess);
        Assert.Empty(_notifier.TenantNotifications);
        Assert.Empty(_notifier.FeatureNotifications);
    }

    [Fact]
    public async Task Feature_creation_notifies_the_feature_scope_only()
    {
        _notifier.Clear();

        var created = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.takeaway", "Online ordering", null, EntitlementType.Boolean)));

        Assert.True(created.IsSuccess);
        Assert.Equal(new[] { "ordering.takeaway" }, _notifier.FeatureNotifications);
        Assert.Empty(_notifier.TenantNotifications);
    }

    [Fact]
    public async Task Feature_deactivation_notifies_the_feature_scope_only()
    {
        await AddFeaturesAsync();
        _notifier.Clear();

        var deactivated = await _service.SetFeatureActiveAsync("store.max_employees_per_branch", false);

        Assert.True(deactivated.IsSuccess);
        Assert.Equal(new[] { "store.max_employees_per_branch" }, _notifier.FeatureNotifications);
        Assert.Empty(_notifier.TenantNotifications);
    }

    /// <summary>Assigns a zero-price plan to a fresh tenant: the subscription is
    /// Active immediately (the initial invoice settles itself), the state the
    /// suspend / reactivate / grace facts start from.</summary>
    private async Task<Guid> AssignActiveTenantAsync(string planCode)
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync(planCode, monthlyPrice: 0m);
        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(tenantId,
            plan.PublishedVersionId!.Value, BillingCycle.Monthly));
        Assert.True(assigned.IsSuccess);
        Assert.Equal(SubscriptionStatus.Active, assigned.Value!.Status);
        return tenantId;
    }

    private async Task AddFeaturesAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(new FeatureInput("store.max_employees_per_branch", "Staff limit", null, EntitlementType.Numeric, "users")))).IsSuccess);
    }

    private async Task<PlanDto> CreatePublishedPlanAsync(string code, int trialDays = 0, decimal monthlyPrice = 1000m)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null, PlanVisibility.Public,
            1, false, monthlyPrice, monthlyPrice * 10, "PKR", trialDays, 3,
            PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true), new EntitlementInput("store.max_employees_per_branch", NumericValue: 10) })));
        Assert.True(created.IsSuccess);
        var published = await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);
        return published.Value!;
    }

    /// <summary>The recording double for the D-101 port: captures every signal
    /// in order, so a fact can assert the exact sequence an operation raised.</summary>
    private sealed class RecordingNotifier : IEntitlementChangeNotifier
    {
        public List<Guid> TenantNotifications { get; } = new();
        public List<string> FeatureNotifications { get; } = new();

        public void NotifyTenantEntitlementChanged(Guid tenantId) => TenantNotifications.Add(tenantId);
        public void NotifyFeatureEntitlementChanged(string featureKey) => FeatureNotifications.Add(featureKey);
        public void Clear() { TenantNotifications.Clear(); FeatureNotifications.Clear(); }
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
