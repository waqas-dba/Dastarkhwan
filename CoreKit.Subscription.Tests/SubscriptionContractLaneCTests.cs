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
/// D-146C (UI/backend contract audit items 7, 8, 11): the public plans
/// projection filters to PubliclyDisplayed features; the summary DTO
/// projects the pending plan change; entitlement projections stamp their
/// source (Plan vs Override); payment instructions can be deleted.
/// </summary>
public sealed class SubscriptionContractLaneCTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;

    public SubscriptionContractLaneCTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Public_plans_exclude_features_not_publicly_displayed()
    {
        await AddFeaturesAsync();
        var plan = await CreatePublishedPlanAsync("PUBLICFILTER");
        Assert.True(plan.IsSuccess, plan.Failure?.Code);

        var publicPlan = Assert.Single((await _service.ListPlansAsync(false, 1, 10)).Items);
        var publicKeys = publicPlan.Entitlements.Select(e => e.FeatureKey).ToArray();
        Assert.Contains("store.digital_menu", publicKeys);
        Assert.DoesNotContain("store.custom_domain", publicKeys);
        Assert.All(publicPlan.Entitlements, e => Assert.Equal(EntitlementSources.Plan, e.Source));

        // The platform listing keeps every entitlement.
        var adminPlan = Assert.Single((await _service.ListPlansAsync(true, 1, 10)).Items);
        Assert.Contains("store.custom_domain", adminPlan.Entitlements.Select(e => e.FeatureKey));
    }

    [Fact]
    public async Task Summary_projects_pending_plan_change_and_entitlement_sources()
    {
        await AddFeaturesAsync();
        var basic = await CreatePublishedPlanAsync("LANECBASIC");
        var pro = await CreatePublishedPlanAsync("LANECPRO", monthlyPrice: 2000m);
        _tenant.Id = Guid.NewGuid();
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, basic.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess, requested.Failure?.Code);
        Assert.Null(requested.Value!.PendingPlanChangeStatus);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", "REF-LANEC", _time.Now.UtcDateTime, 1000m, null, "key-lanec", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true, new VerifyManualPaymentRequest())).IsSuccess);

        // Override one value: its projection is stamped Override, the rest Plan.
        var overridden = await _service.SetOverridesAsync(_tenant.Id.Value,
            new[] { new EntitlementInput("store.max_employees_per_branch", NumericValue: 25) }, new ChangeSubscriptionRequest("lane c"));
        Assert.True(overridden.IsSuccess, overridden.Failure?.Code);
        Assert.Equal(EntitlementSources.Override,
            overridden.Value!.Entitlements.Single(e => e.FeatureKey == "store.max_employees_per_branch").Source);
        Assert.Equal(EntitlementSources.Plan,
            overridden.Value.Entitlements.Single(e => e.FeatureKey == "store.digital_menu").Source);

        var change = await _service.RequestChangeAsync(
            new ChangePlanRequest(pro.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Code);
        var current = (await _service.GetCurrentAsync()).Value!;
        Assert.Equal("Pending", current.PendingPlanChangeStatus);
        Assert.Equal(pro.Value.PublishedVersionId, current.PendingPlanVersionId);
        Assert.Equal("Plan LANECPRO", current.PendingPlanName);
        Assert.Equal(BillingCycle.Monthly, current.PendingBillingCycle);
        Assert.Equal(PendingChangeKinds.Upgrade, current.PendingChangeKind);
        Assert.NotNull(current.PendingChangeInvoiceId);
        Assert.Null(current.PendingChangeAtUtc);
        Assert.NotNull(current.PendingChangeRequestedAtUtc);

        // The platform list projection carries the same fields.
        var listed = Assert.Single((await _service.ListSubscriptionsAsync(_tenant.Id, null, 1, 10)).Items);
        Assert.Equal("Pending", listed.PendingPlanChangeStatus);
        Assert.Equal("Plan LANECPRO", listed.PendingPlanName);
    }

    [Fact]
    public async Task Payment_instruction_can_be_deleted_and_the_delete_is_audited()
    {
        var upserted = await _service.UpsertPaymentInstructionAsync(new UpsertPaymentInstructionRequest(
            "BankTransfer", "Dastarkhwan (Pvt) Ltd", "PK00-1234", null));
        Assert.True(upserted.IsSuccess, upserted.Failure?.Code);

        var deleted = await _service.DeletePaymentInstructionAsync(upserted.Value!.Id);
        Assert.True(deleted.IsSuccess, deleted.Failure?.Code);
        Assert.Empty(await _service.ListPaymentInstructionsAsync());
        Assert.Empty(await _service.ListTenantPaymentInstructionsAsync());
        Assert.Contains(await _db.AuditLogs.IgnoreQueryFilters().ToListAsync(),
            x => x.Operation == "payment_instruction.deleted");

        var again = await _service.DeletePaymentInstructionAsync(upserted.Value.Id);
        Assert.False(again.IsSuccess);
        Assert.Equal(404, again.Failure!.HttpStatus);
    }

    private async Task AddFeaturesAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.max_employees_per_branch", "Staff limit", null, EntitlementType.Numeric, "users")))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.custom_domain", "Internal flag", null, EntitlementType.Boolean,
                PubliclyDisplayed: false)))).IsSuccess);
    }

    private async Task<SubscriptionResult<PlanDto>> CreatePublishedPlanAsync(string code, decimal monthlyPrice = 1000m)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null,
            PlanVisibility.Public, 1, false, monthlyPrice, monthlyPrice * 10, "PKR", 0, 3,
            PlanFixture.Complete(new[]
            {
                new EntitlementInput("store.digital_menu", true),
                new EntitlementInput("store.max_employees_per_branch", NumericValue: 10),
                new EntitlementInput("store.custom_domain", true)
            })));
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
