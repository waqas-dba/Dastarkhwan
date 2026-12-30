using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;
using CoreKit.Subscription.Tests.Support;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// D-060 (Theme G / QA-8) logging pins for the settlement-critical paths: an
/// approved payment's settlement, a review rejection, an operator cash
/// recording, and a lifecycle-sweep transition must each leave a structured log
/// line — before this theme a production incident on these paths could only be
/// diagnosed from database state. The harness mirrors SubscriptionServiceTests
/// (provider-selectable TestDb, D-062; allow-all permission checker) with a CapturingLogger
/// injected through the service's optional logger parameter.
/// </summary>
public sealed class SubscriptionLoggingTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly CapturingLogger<SubscriptionService> _logger = new();
    private readonly SubscriptionService _service;
    private readonly Guid _actor = Guid.NewGuid();

    public SubscriptionLoggingTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        var accessor = new TestHttpContextAccessor(_actor);
        _service = new SubscriptionService(_db, _tenant, accessor, _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true), logger: _logger);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Approving_a_payment_logs_the_settlement()
    {
        var tenantId = await StartPaidSubscriptionAsync("LOGSETTLE");
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "TXN-LOG-1", _time.Now.UtcDateTime, 1000m, "Paid", "key-log-1", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);

        var verified = await _service.VerifyPaymentAsync(submitted.Value!.Id, approve: true, new VerifyManualPaymentRequest("checked"));

        Assert.True(verified.IsSuccess);
        var settled = Assert.Single(_logger.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("settled invoice"));
        Assert.Contains(submitted.Value.Id.ToString(), settled.Message);
        Assert.Contains(tenantId.ToString(), settled.Message);
    }

    [Fact]
    public async Task Rejecting_a_payment_logs_the_decision_and_no_settlement()
    {
        await StartPaidSubscriptionAsync("LOGREJECT");
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "TXN-LOG-2", _time.Now.UtcDateTime, 1000m, "Paid", "key-log-2", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);

        var rejected = await _service.VerifyPaymentAsync(submitted.Value!.Id, approve: false, new VerifyManualPaymentRequest("blurry proof"));

        Assert.True(rejected.IsSuccess);
        Assert.Contains(_logger.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("rejected at review")
                && e.Message.Contains(submitted.Value.Id.ToString()));
        Assert.DoesNotContain(_logger.Entries, e => e.Message.Contains("settled invoice"));
    }

    [Fact]
    public async Task Recording_cash_logs_the_recording_and_its_settlement()
    {
        var tenantId = await StartPaidSubscriptionAsync("LOGCASH");
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();

        var recorded = await _service.RecordCashPaymentAsync(tenantId,
            new RecordCashPaymentRequest(invoice.Id, invoice.Total, "Paid at the office"));

        Assert.True(recorded.IsSuccess);
        Assert.Contains(_logger.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("Cash payment")
                && e.Message.Contains(recorded.Value!.Id.ToString()));
        Assert.Contains(_logger.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("settled invoice"));
    }

    [Fact]
    public async Task Lifecycle_sweep_logs_the_renewal_transition_into_grace()
    {
        var tenantId = await StartPaidSubscriptionAsync("LOGSWEEP");
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "TXN-LOG-3", _time.Now.UtcDateTime, 1000m, "Paid", "key-log-3", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess);
        Assert.True((await _service.VerifyPaymentAsync(submitted.Value!.Id, approve: true, new VerifyManualPaymentRequest())).IsSuccess);
        var subscriptionId = (await _service.GetCurrentAsync()).Value!.Id;
        _logger.Entries.Clear();

        // Past the 30-day period end (D-043 fixed cycles), unpaid: the sweep
        // renews the row into PastDue (the plan carries 3 grace days).
        _time.Now = _time.Now.AddDays(31);
        var processed = await _service.ProcessDueAsync(50);

        Assert.True(processed > 0);
        var transition = Assert.Single(_logger.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("renewed by the lifecycle sweep"));
        Assert.Contains(subscriptionId.ToString(), transition.Message);
        Assert.Contains(tenantId.ToString(), transition.Message);
        Assert.Contains(nameof(SubscriptionStatus.PastDue), transition.Message);
    }

    /// <summary>Creates the feature + published plan (price 1000, grace 3) and a
    /// non-trial subscription for a fresh tenant; returns the tenant id. Mirrors
    /// the SubscriptionServiceTests helpers.</summary>
    private async Task<Guid> StartPaidSubscriptionAsync(string planCode)
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(planCode, $"Plan {planCode}", null,
            PlanVisibility.Public, 1, false, 1000m, 10000m, "PKR", 0, 3,
            PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true) })));
        Assert.True(created.IsSuccess);
        var published = await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);

        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, published.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess);
        return tenantId;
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
