using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// D-101 acceptance fact for DATA-03, end to end: the REAL SubscriptionService,
/// the REAL SubscriptionEntitlementReader and the REAL StoreEntitlementGate
/// (over a real IMemoryCache) composed around one EntitlementGenerationTracker
/// — the instance DI registers as both the gate's generation source and
/// Subscription's IEntitlementChangeNotifier. Before D-101 the gate's answer
/// was TTL-bound, so a suspension kept granting for up to five minutes; here
/// the gate's VERY NEXT read after each committed change must reflect it, in
/// both directions.
///
/// Placement: the brief's first choice was the Integration suite, but that
/// suite composes services over fakes for their module ports and carries no
/// EF/SQLite DbContext harness for a real SubscriptionService + reader pair —
/// its composition pins are descriptor- and source-level. The fact therefore
/// lives here, in the gate's own suite, with the real Subscription stack
/// composed in the fixture below (the brief's recorded fallback).
/// </summary>
public sealed class StoreEntitlementFreshnessTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly SubscriptionService _subscriptions;
    private readonly StoreEntitlementGate _gate;

    public StoreEntitlementFreshnessTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        // ONE tracker instance shared by both sides — the DI shape (singleton):
        // the gate reads generations from it, Subscription signals into it.
        var tracker = new EntitlementGenerationTracker();
        _subscriptions = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new AllowAllSubscriptionPermissions(), entitlementChanges: tracker);
        var reader = new SubscriptionEntitlementReader(_db, _time);
        _gate = new StoreEntitlementGate(reader, _cache, null, tracker);
    }

    public void Dispose() { _cache.Dispose(); _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Suspend_and_reactivate_are_visible_to_the_gate_on_the_very_next_read()
    {
        // The feature Store asks about, on a published zero-price plan: the
        // assignment is Active immediately, granting a branch limit of 2.
        Assert.True((await _subscriptions.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput(StoreFeatureKeys.MaxBranches, "Max branches", null, EntitlementType.Numeric, "branches")))).IsSuccess);
        await PlanFixture.EnsureRegistryFeaturesAsync(_subscriptions);
        var created = await _subscriptions.CreatePlanAsync(new CreatePlanRequest("FRESH", "Freshness plan", null,
            PlanVisibility.Public, 1, false, 0m, 0m, "PKR", 0, 3,
            PlanFixture.Complete(new[] { new EntitlementInput(StoreFeatureKeys.MaxBranches, NumericValue: 2) })));
        Assert.True(created.IsSuccess);
        var published = await _subscriptions.PublishAsync(created.Value!.Id, new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);

        var tenantId = Guid.NewGuid();
        var assigned = await _subscriptions.AssignAsync(new AssignSubscriptionRequest(tenantId,
            published.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));
        Assert.True(assigned.IsSuccess);

        // First read resolves through the real reader and memoises limit 2.
        Assert.Equal(2, (await _gate.GetBranchLimitAsync(tenantId)).Limit);

        // Suspend: the gate's very next read denies — no TTL wait (DATA-03).
        Assert.True((await _subscriptions.SuspendAsync(tenantId, new ChangeSubscriptionRequest("operator"))).IsSuccess);
        var suspended = await _gate.GetBranchLimitAsync(tenantId);
        Assert.Equal(0, suspended.Limit);
        Assert.False(suspended.AllowsCreation(0));

        // Reactivate: the very next read grants again.
        Assert.True((await _subscriptions.ReactivateAsync(tenantId, new ChangeSubscriptionRequest("operator"))).IsSuccess);
        Assert.Equal(2, (await _gate.GetBranchLimitAsync(tenantId)).Limit);
    }

    /// <summary>The allow-all double for Subscription's permission port (D-030),
    /// mirroring the Subscription suite's FakeSubscriptionPermissionChecker:
    /// this fixture's actor is a fully privileged platform operator.</summary>
    private sealed class AllowAllSubscriptionPermissions : ISubscriptionPermissionChecker
    {
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> HasFreshPermissionAsync(string permission, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default) => Task.FromResult(true);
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
