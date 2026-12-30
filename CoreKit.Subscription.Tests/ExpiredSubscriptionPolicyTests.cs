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
/// D-127 (B-16): the expired-subscription policy, pinned leg by leg. The
/// behaviour was emergent before this round; the decision ADOPTS it:
/// (1) ordering / entitlement-gated capabilities are OFF on lapse — the
/// entitlement reader answers unconfigured for every key; (2) the back
/// office stays ON — the tenant can still settle existing business,
/// submitting payment against an invoice that already exists; (3) data is
/// retained and readable — invoices, payments and the subscription episode
/// itself stay listed on the tenant surfaces after the lapse.
/// </summary>
public sealed class ExpiredSubscriptionPolicyTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly SubscriptionEntitlementReader _entitlements;
    private readonly Guid _actor = Guid.NewGuid();

    public ExpiredSubscriptionPolicyTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
        _entitlements = new SubscriptionEntitlementReader(_db, _time);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Expired_subscription_loses_every_entitlement()
    {
        var tenantId = await AssignAndActivateAsync("EXPOFF");
        Assert.True((await _entitlements.GetEntitlementAsync(tenantId, "store.digital_menu")).Configured);
        Assert.True(await _entitlements.HasFeatureAsync(tenantId, "store.digital_menu"));
        Assert.Equal(10m, await _entitlements.GetNumericLimitAsync(tenantId, "store.max_employees_per_branch"));

        await ExpireAsync(tenantId);

        // Leg 1: gated capabilities off — identical answers to a tenant that
        // never subscribed (fail closed, no residue of the lapsed plan).
        var after = await _entitlements.GetEntitlementAsync(tenantId, "store.digital_menu");
        Assert.False(after.Configured);
        Assert.False(await _entitlements.HasFeatureAsync(tenantId, "store.digital_menu"));
        Assert.Null(await _entitlements.GetNumericLimitAsync(tenantId, "store.max_employees_per_branch"));
        Assert.False(await _entitlements.IsWithinLimitAsync(tenantId, "store.max_employees_per_branch", 0));
        Assert.Equal(SubscriptionStatus.Expired, await _entitlements.GetStatusAsync(tenantId));
    }

    [Fact]
    public async Task Expired_tenant_can_still_settle_an_existing_invoice()
    {
        var tenantId = await AssignAsync("EXPON");
        await ExpireAsync(tenantId);

        // Leg 2: settle existing business stays on. The initial invoice was
        // issued before the lapse and is still open; the tenant's payment
        // submission against it is accepted for platform review exactly as
        // it would be for a live subscription.
        _tenant.Id = tenantId;
        var invoices = await _service.ListTenantInvoicesAsync(1, 10);
        var invoice = Assert.Single(invoices.Items);
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", "EXPIRED-SETTLE-1", _time.Now.UtcDateTime, invoice.Total, null, "expired-settle-1", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess, submitted.Failure?.Code);
        Assert.Equal(ManualPaymentStatus.PendingReview, submitted.Value!.Status);

        var payments = await _service.ListTenantPaymentsAsync(1, 10);
        Assert.Single(payments.Items);
    }

    [Fact]
    public async Task Expired_tenant_keeps_its_records()
    {
        var tenantId = await AssignAndActivateAsync("EXPKEEP");
        await ExpireAsync(tenantId);

        // Leg 3: data retained and readable — the money trail and the
        // episode itself remain on the tenant's own surfaces after lapse.
        _tenant.Id = tenantId;
        Assert.Single((await _service.ListTenantInvoicesAsync(1, 10)).Items);
        Assert.Single((await _service.ListTenantPaymentsAsync(1, 10)).Items);
        var history = await _service.ListTenantSubscriptionHistoryAsync(1, 10);
        var episode = Assert.Single(history.Items);
        Assert.Equal(SubscriptionStatus.Expired, episode.Status);
        Assert.Equal(tenantId, episode.TenantId);
    }

    // -----------------------------------------------------------------------

    private async Task<Guid> AssignAsync(string code)
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync(code);
        Assert.True(plan.IsSuccess);
        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Code);
        return tenantId;
    }

    private async Task<Guid> AssignAndActivateAsync(string code)
    {
        var tenantId = await AssignAsync(code);
        _tenant.Id = tenantId;
        var invoice = Assert.Single((await _service.ListTenantInvoicesAsync(1, 10)).Items);
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", $"ACT-{code}", _time.Now.UtcDateTime, invoice.Total, null, $"act-{code}", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(submitted.IsSuccess, submitted.Failure?.Code);
        var verified = await _service.VerifyPaymentAsync(submitted.Value!.Id, true, new VerifyManualPaymentRequest());
        Assert.True(verified.IsSuccess, verified.Failure?.Code);
        Assert.Equal(SubscriptionStatus.Active, (await _service.GetCurrentAsync()).Value!.Status);
        return tenantId;
    }

    private async Task ExpireAsync(Guid tenantId)
    {
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        row.Status = SubscriptionStatus.Expired;
        row.CurrentPeriodEndsAtUtc = _time.Now.AddDays(-1).UtcDateTime;
        row.GraceEndsAtUtc = _time.Now.AddDays(-1).UtcDateTime;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task AddFeaturesAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(new FeatureInput("store.max_employees_per_branch", "Staff limit", null, EntitlementType.Numeric, "users")))).IsSuccess);
    }

    private async Task<SubscriptionResult<PlanDto>> CreatePublishedPlanAsync(string code)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null, PlanVisibility.Public,
            1, false, 1000m, 10000m, "PKR", 0, 3,
            PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true), new EntitlementInput("store.max_employees_per_branch", NumericValue: 10) })));
        if (!created.IsSuccess) return created;
        return await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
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
