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

/// <summary>Review R3 (M-4), D-175 amended: downgrade applies at renewal + platform
/// force-override path.</summary>
public sealed class ReviewRound3SubscriptionTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly FakeUsage _usage = new();
    private readonly SubscriptionService _service;
    private readonly Guid _actor = Guid.NewGuid();

    public ReviewRound3SubscriptionTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true), usage: _usage);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private sealed class FakeUsage : ISubscriptionUsagePort
    {
        public int ActiveBranches;
        public Task<SubscriptionUsageDto?> GetUsageAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<SubscriptionUsageDto?>(
                new SubscriptionUsageDto(ActiveBranches, false, false, false, false, false));
    }

    private async Task<Guid> CreatePublishedPlanAsync(string code, decimal price, decimal branches)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null,
            PlanVisibility.Public, 1, false, price, price * 10, "PKR", 0, 3,
            PlanFixture.Complete(new[] { new EntitlementInput(KnownEntitlementKeys.StoreMaxBranches, NumericValue: branches) })));
        Assert.True(created.IsSuccess, created.Failure?.Code);
        var published = await _service.PublishAsync(created.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Code);
        return published.Value!.PublishedVersionId!.Value;
    }

    private async Task<Guid> SetupAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput(KnownEntitlementKeys.StoreMaxBranches, "Branches", null,
                EntitlementType.Numeric)))).IsSuccess);
        var big = await CreatePublishedPlanAsync("BIG", 3000m, 5);
        var small = await CreatePublishedPlanAsync("SMALL", 1000m, 1);
        var tenantId = Guid.NewGuid();
        _tenant.Id = tenantId;
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, big, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess, requested.Failure?.Code);
        var invoice = (await _service.ListTenantInvoicesAsync(1, 10)).Items.Single();
        var payment = await _service.SubmitPaymentAsync(new SubmitManualPaymentRequest(
            invoice.Id, "BankTransfer", "REF-r3", _time.Now.UtcDateTime, invoice.Total, null, "r3-key", SenderName: "Test Sender", SenderMobile: "03001234567"));
        Assert.True(payment.IsSuccess, payment.Failure?.Code);
        Assert.True((await _service.VerifyPaymentAsync(payment.Value!.Id, true,
            new VerifyManualPaymentRequest())).IsSuccess);
        _small = small;
        return tenantId;
    }
    private Guid _small;

    [Fact]
    public async Task Downgrade_applies_at_renewal_even_when_usage_grew_over_limit()
    {
        var tenantId = await SetupAsync();
        _usage.ActiveBranches = 1; // fits SMALL at scheduling time
        var change = await _service.RequestChangeAsync(new ChangePlanRequest(_small, BillingCycle.Monthly));
        Assert.True(change.IsSuccess, change.Failure?.Code);

        _usage.ActiveBranches = 3; // usage grows before renewal
        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        var bigVersion = row.PlanVersionId;
        row.CurrentPeriodEndsAtUtc = _time.Now.UtcDateTime.AddHours(-1);
        // The downgrade's own date is the renewal instant:
        // lifecycle honours PendingChangeAtUtc, so seeding the
        // period end earlier must move the change date with it.
        row.PendingChangeAtUtc = row.CurrentPeriodEndsAtUtc;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        await _service.ProcessDueAsync(50);

        var after = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        // D-175 owner extension: the scheduled downgrade snapshot
        // applies at renewal even over the new limit — resources
        // are never auto-deleted; additions over the limit are
        // refused by the limit gates from here on.
        Assert.Equal(_small, after.PlanVersionId);
        Assert.Null(after.PendingPlanVersionId);
        Assert.Equal(1000m, after.AgreedPrice);
    }

    [Fact]
    public async Task Platform_force_override_requires_reason_and_is_audited()
    {
        var tenantId = await SetupAsync();
        _usage.ActiveBranches = 3;
        var reduction = new[] { new EntitlementInput(KnownEntitlementKeys.StoreMaxBranches, NumericValue: 1) };

        var blocked = await _service.SetOverridesAsync(tenantId, reduction, new ChangeSubscriptionRequest());
        Assert.False(blocked.IsSuccess);
        Assert.Equal("subscription.downgrade_blocked", blocked.Failure!.Code);

        var noReason = await _service.SetOverridesAsync(tenantId, reduction,
            new ChangeSubscriptionRequest(null, ForceDowngrade: true));
        Assert.False(noReason.IsSuccess);
        Assert.Equal("subscription.validation", noReason.Failure!.Code);

        var forced = await _service.SetOverridesAsync(tenantId, reduction,
            new ChangeSubscriptionRequest("Tenant cut off for abuse", ForceDowngrade: true));
        Assert.True(forced.IsSuccess, forced.Failure?.Code);
        Assert.True(await _db.AuditLogs.IgnoreQueryFilters().AnyAsync(x =>
            x.TenantId == tenantId && x.Operation == "subscription.overrides_updated"
            && x.Reason != null && x.Reason.StartsWith("FORCED downgrade override:")));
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
