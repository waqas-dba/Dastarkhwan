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
/// D-127 (B-18): the tenant's own subscription audit and episode history.
/// The audit surface is own-tenant only (scope comes from the resolved
/// tenant, never a caller-supplied id) and projects WITHOUT the
/// platform-internal fields — TenantSubscriptionAuditDto has no TenantId
/// and no ActorId member at all, so the platform operator's identity
/// cannot leak through this surface by construction. The history surface
/// lists every episode the tenant has held, including expired ones (the
/// B-16 data-retention leg made visible).
/// </summary>
public sealed class TenantSubscriptionHistoryTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    private readonly Guid _actor = Guid.NewGuid();

    public TenantSubscriptionHistoryTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Tenant_audit_lists_only_the_callers_own_entries()
    {
        var (tenantA, subA) = await AssignAsync("HIST-A");
        var (_, subB) = await AssignAsync("HIST-B");

        _tenant.Id = tenantA;
        var audit = await _service.ListTenantAuditAsync(1, 50);

        Assert.NotEmpty(audit.Items);
        Assert.All(audit.Items, x => Assert.Equal("subscription", x.EntityType));
        // Audit EntityId is stored in "N" format (the AddAuditAsync shape).
        Assert.Contains(audit.Items, x => x.Operation == "subscription.assigned" && x.EntityId == subA.ToString("N"));
        // The other tenant's assignment is written in the same store with
        // the same operation name — it must never appear here.
        Assert.DoesNotContain(audit.Items, x => x.EntityId == subB.ToString("N"));
    }

    [Fact]
    public async Task Tenant_audit_projection_carries_no_platform_internal_fields()
    {
        // The projection type itself is the pin: it declares neither a
        // TenantId nor an ActorId member, so neither can be serialized to
        // the tenant surface.
        var members = typeof(TenantSubscriptionAuditDto).GetProperties().Select(p => p.Name).ToArray();
        Assert.DoesNotContain("ActorId", members);
        Assert.DoesNotContain("TenantId", members);
        Assert.Contains("Operation", members);
        Assert.Contains("Reason", members);
        Assert.Contains("OccurredAtUtc", members);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task History_lists_current_and_expired_episodes_for_the_owning_tenant_only()
    {
        var (tenantA, _) = await AssignAsync("HIST-C");
        var (tenantB, _) = await AssignAsync("HIST-D");

        var row = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantA);
        row.Status = SubscriptionStatus.Expired;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        _tenant.Id = tenantA;
        var history = await _service.ListTenantSubscriptionHistoryAsync(1, 50);
        var episode = Assert.Single(history.Items);
        Assert.Equal(tenantA, episode.TenantId);
        Assert.Equal(SubscriptionStatus.Expired, episode.Status);

        _tenant.Id = tenantB;
        var other = await _service.ListTenantSubscriptionHistoryAsync(1, 50);
        Assert.Single(other.Items);
        Assert.Equal(tenantB, other.Items[0].TenantId);
    }

    [Fact]
    public async Task History_and_audit_answer_empty_pages_without_the_view_permission()
    {
        var denied = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(_actor), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: false));
        _tenant.Id = Guid.NewGuid();

        var audit = await denied.ListTenantAuditAsync(1, 20);
        var history = await denied.ListTenantSubscriptionHistoryAsync(1, 20);

        Assert.Empty(audit.Items);
        Assert.Equal(0, audit.TotalCount);
        Assert.Empty(history.Items);
        Assert.Equal(0, history.TotalCount);
    }

    // -----------------------------------------------------------------------

    private bool _featureCreated;

    private async Task<(Guid TenantId, Guid SubscriptionId)> AssignAsync(string code)
    {
        if (!_featureCreated)
        {
            Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
                new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
            _featureCreated = true;
        }
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null, PlanVisibility.Public,
            1, false, 1000m, 10000m, "PKR", 0, 3,
            PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true) })));
        Assert.True(created.IsSuccess, created.Failure?.Code);
        var published = await _service.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Code);
        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, published.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(assigned.IsSuccess, assigned.Failure?.Code);
        return (tenantId, assigned.Value!.Id);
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
