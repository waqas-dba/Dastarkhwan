using System.Security.Claims;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Subscription.Tests;

public sealed class SubscriptionServiceTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly SubscriptionEntitlementReader _entitlements;
    private readonly Guid _actor = Guid.NewGuid();

    public SubscriptionServiceTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(new DbContextOptionsBuilder<SubscriptionDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        accessor.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", _actor.ToString()) }, "test"));
        _service = new SubscriptionService(_db, _tenant, accessor, _time);
        _entitlements = new SubscriptionEntitlementReader(_db, _time);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }

    [Fact]
    public async Task Published_plan_versions_are_immutable_and_new_versions_preserve_history()
    {
        await AddFeaturesAsync();
        var created = await CreatePublishedPlanAsync("STARTER", trialDays: 5);
        Assert.True(created.IsSuccess);
        var planId = created.Value!.Id;
        var v1 = created.Value.PublishedVersionId!.Value;

        var draft = await _service.CreateNextDraftAsync(planId);
        Assert.True(draft.IsSuccess);
        Assert.Equal(2, draft.Value!.DraftVersion!.VersionNumber);
        var updated = await _service.UpdateDraftAsync(planId, DraftRequest(price: 1500));
        Assert.True(updated.IsSuccess);
        Assert.Equal(1500m, updated.Value!.DraftVersion!.MonthlyPrice);
        var publicPlans = await _service.ListPlansAsync(false, 1, 10);
        Assert.All(publicPlans.Items, x => Assert.Null(x.DraftVersion));
        var adminPlans = await _service.ListPlansAsync(true, 1, 10);
        Assert.Contains(adminPlans.Items, x => x.Id == planId && x.DraftVersion?.VersionNumber == 2);
        var published = await _service.PublishAsync(planId, new PublishPlanRequest(_time.Now.AddMinutes(1).UtcDateTime));

        Assert.True(published.IsSuccess);
        Assert.Equal(v1, await _db.PlanVersions.Where(x => x.VersionNumber == 1).Select(x => x.Id).SingleAsync());
        Assert.Equal(1000m, await _db.PlanVersions.Where(x => x.Id == v1).Select(x => x.MonthlyPrice).SingleAsync());
        Assert.Equal(1500m, published.Value!.MonthlyPrice);
        var versions = await _service.ListPlanVersionsAsync(planId);
        Assert.Equal(new[] { 2, 1 }, versions.Select(x => x.VersionNumber));
        Assert.All(versions, x => Assert.Equal(PlanStatus.Published, x.Status));
    }

    [Fact]
    public async Task Tenant_trial_resolves_features_and_limit_then_expiry_fails_closed()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("TRIAL", trialDays: 2);
        _tenant.Id = Guid.NewGuid();

        var result = await _service.RequestPlanAsync(new TenantPlanRequest(plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));

        Assert.True(result.IsSuccess);
        Assert.Equal(SubscriptionStatus.Trialing, result.Value!.Status);
        Assert.True(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "digital_menu"));
        Assert.Equal(10m, await _entitlements.GetNumericLimitAsync(_tenant.Id.Value, "staff_limit"));
        _time.Now = _time.Now.AddDays(2);
        Assert.Equal(SubscriptionStatus.PastDue, await _entitlements.GetStatusAsync(_tenant.Id.Value));
        Assert.True(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "digital_menu"));
        _time.Now = _time.Now.AddDays(3);
        Assert.False(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "digital_menu"));
    }

    [Fact]
    public async Task Manual_payment_requires_admin_verification_to_activate_and_settle_invoice()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("PAID", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        var requested = await _service.RequestPlanAsync(new TenantPlanRequest(plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, StartTrial: false));
        var invoice = await _service.ListTenantInvoicesAsync(1, 10);
        var submitted = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Items.Single().Id,
            "BankTransfer", "TXN-001", _time.Now.UtcDateTime, 1000m, "Paid", "request-1"));

        Assert.True(requested.IsSuccess);
        Assert.True(submitted.IsSuccess);
        Assert.Equal(ManualPaymentStatus.PendingReview, submitted.Value!.Status);
        Assert.False(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "digital_menu"));

        var verified = await _service.VerifyPaymentAsync(submitted.Value.Id, approve: true, new VerifyManualPaymentRequest("checked"));
        Assert.True(verified.IsSuccess);
        Assert.True(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "digital_menu"));
        var paidInvoice = await _service.ListTenantInvoicesAsync(1, 10);
        Assert.Equal(InvoiceStatus.Paid, paidInvoice.Items.Single().Status);
        Assert.Equal(0m, paidInvoice.Items.Single().Outstanding);
    }

    [Fact]
    public async Task Tenant_specific_override_is_separate_and_effective()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("OVERRIDE", trialDays: 0, monthlyPrice: 0);
        _tenant.Id = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id.Value,
            plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));

        var changed = await _service.SetOverridesAsync(_tenant.Id.Value,
            new[] { new EntitlementInput("staff_limit", NumericValue: 25) }, new ChangeSubscriptionRequest("contract"));

        Assert.True(assigned.IsSuccess);
        Assert.True(changed.IsSuccess);
        Assert.Equal(10m, await _db.PlanEntitlements.Where(x => x.FeatureKey == "staff_limit").Select(x => x.NumericValue).SingleAsync());
        Assert.Equal(25m, await _entitlements.GetNumericLimitAsync(_tenant.Id.Value, "staff_limit"));
    }

    [Fact]
    public async Task Renewal_is_idempotent_and_expiry_worker_is_retry_safe()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("RENEW", trialDays: 0, monthlyPrice: 0);
        _tenant.Id = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id.Value,
            plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));
        var first = await _service.RenewAsync();
        var second = await _service.RenewAsync();
        Assert.Equal(first.Value!.Id, second.Value!.Id);

        _time.Now = _time.Now.AddMonths(1);
        Assert.Equal(1, await _service.ProcessDueAsync(50));
        Assert.Equal(0, await _service.ProcessDueAsync(50));
        Assert.True(assigned.IsSuccess);
        Assert.Equal(SubscriptionStatus.Active, await _entitlements.GetStatusAsync(_tenant.Id.Value));
    }

    [Fact]
    public async Task Payment_idempotency_key_cannot_be_reused_with_changed_details()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("IDEMPOTENT", trialDays: 0);
        _tenant.Id = Guid.NewGuid();
        await _service.RequestPlanAsync(new TenantPlanRequest(plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, false));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var request = new SubmitManualPaymentRequest(invoice.Id, "BankTransfer", "REF-A", _time.Now.UtcDateTime, 1000m, null, "same-key");
        Assert.True((await _service.SubmitPaymentAsync(request)).IsSuccess);
        var conflict = await _service.SubmitPaymentAsync(request with { Reference = "REF-B" });
        Assert.False(conflict.IsSuccess);
        Assert.Equal("subscription.idempotency_conflict", conflict.Failure!.Code);
    }

    [Fact]
    public async Task Tenant_cannot_read_or_pay_another_tenants_invoice()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("ISOLATION", trialDays: 0);
        var owner = Guid.NewGuid();
        _tenant.Id = owner;
        await _service.RequestPlanAsync(new TenantPlanRequest(plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, false));
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();

        _tenant.Id = Guid.NewGuid();
        var read = await _service.GetTenantInvoiceAsync(invoice.Id);
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(invoice.Id,
            "BankTransfer", "TXN-FOREIGN", _time.Now.UtcDateTime, 1000m, null, "foreign-key"));

        Assert.False(read.IsSuccess);
        Assert.Equal("subscription.invoice_not_found", read.Failure!.Code);
        Assert.False(payment.IsSuccess);
        Assert.Equal("subscription.invoice_not_found", payment.Failure!.Code);
    }

    [Fact]
    public async Task Grace_period_and_expiry_are_enforced_before_lifecycle_worker_runs()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("EXPIRE", trialDays: 0, monthlyPrice: 0);
        _tenant.Id = Guid.NewGuid();
        await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id.Value,
            plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));
        _time.Now = _time.Now.AddMonths(1);

        Assert.Equal(SubscriptionStatus.PastDue, await _entitlements.GetStatusAsync(_tenant.Id.Value));
        Assert.True(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "digital_menu"));
        _time.Now = _time.Now.AddDays(3);
        Assert.Equal(SubscriptionStatus.Expired, await _entitlements.GetStatusAsync(_tenant.Id.Value));
        Assert.False(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "digital_menu"));
    }

    [Fact]
    public async Task Scheduled_subscription_does_not_grant_entitlements_before_its_start()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("SCHEDULED", trialDays: 0, monthlyPrice: 0);
        _tenant.Id = Guid.NewGuid();
        var start = _time.Now.AddDays(1).UtcDateTime;
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id.Value,
            plan.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, StartsAtUtc: start));

        Assert.True(assigned.IsSuccess);
        Assert.Equal(SubscriptionStatus.Pending, await _entitlements.GetStatusAsync(_tenant.Id.Value));
        Assert.False(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "digital_menu"));
        _time.Now = _time.Now.AddDays(1);
        Assert.Equal(SubscriptionStatus.Active, await _entitlements.GetStatusAsync(_tenant.Id.Value));
        Assert.True(await _entitlements.HasFeatureAsync(_tenant.Id.Value, "digital_menu"));
    }

    [Fact]
    public async Task Invalid_enum_values_and_null_entitlement_keys_are_rejected()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("VALIDATION", trialDays: 0, monthlyPrice: 0);
        _tenant.Id = Guid.NewGuid();
        var invalidCycle = await _service.RequestPlanAsync(new TenantPlanRequest(
            plan.Value!.PublishedVersionId!.Value, (BillingCycle)77, StartTrial: false));
        var invalidFeatureType = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("invalid_type", "Invalid type", null, (EntitlementType)77)));
        var nullEntitlementKey = await _service.CreatePlanAsync(new CreatePlanRequest("NULLKEY", "Null key",
            null, "Standard", PlanVisibility.Public, 1, false, 1, 10, "PKR", 0, 0,
            new[] { new EntitlementInput(null!) }));

        Assert.False(invalidCycle.IsSuccess);
        Assert.False(invalidFeatureType.IsSuccess);
        Assert.False(nullEntitlementKey.IsSuccess);
        Assert.Equal(0, await _db.Subscriptions.CountAsync());
        Assert.False(await _db.Plans.AnyAsync(x => x.Code == "NULLKEY"));
        Assert.False(await _db.Features.AnyAsync(x => x.Key == "invalid_type"));
    }

    private async Task AddFeaturesAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(new FeatureInput("digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(new FeatureInput("staff_limit", "Staff limit", null, EntitlementType.Numeric, "users")))).IsSuccess);
    }

    private async Task<SubscriptionResult<PlanDto>> CreatePublishedPlanAsync(string code, int trialDays, decimal monthlyPrice = 1000m)
    {
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null, "Standard", PlanVisibility.Public,
            1, false, monthlyPrice, monthlyPrice * 10, "PKR", trialDays, 3,
            new[] { new EntitlementInput("digital_menu", true), new EntitlementInput("staff_limit", NumericValue: 10) }));
        if (!created.IsSuccess) return created;
        return await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
    }

    private static UpdateDraftPlanRequest DraftRequest(decimal price)
        => new("Updated plan", null, "Standard", PlanVisibility.Public, 1, false, price, price * 10,
            "PKR", 5, 3, new[] { new EntitlementInput("digital_menu", true), new EntitlementInput("staff_limit", NumericValue: 10) });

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
