using CoreKit.Access.Contracts;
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
/// ENT folds (MVP readiness round): the same-plan re-snapshot guard
/// (a newer version of the same plan must not cut entitlements below
/// current usage at renewal) and the entitlement reader's RLS tenant
/// scope (anonymous explicit-tenant reads — the public WhatsApp
/// handoff — must enter that tenant's scope or RLS returns zero rows
/// and every entitled store answers the generic 404).
/// Sandbox SQLite evidence.
/// </summary>
public sealed class EntitlementFoldTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero) };
    private readonly FakeUsage _usage = new();
    private readonly SubscriptionService _service;
    private DateTime Now => _time.Now.UtcDateTime;

    public EntitlementFoldTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant,
            new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true), usage: _usage);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private sealed class FakeUsage : ISubscriptionUsagePort
    {
        public int ActiveBranches;
        public int MaxEmployeesOnBranch = -1;
        public Task<SubscriptionUsageDto?> GetUsageAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult<SubscriptionUsageDto?>(new SubscriptionUsageDto(
                ActiveBranches, false, false, false, false, false,
                MaxEmployeesOnBranch: MaxEmployeesOnBranch));
    }

    [Fact]
    public async Task Same_plan_resnapshot_holds_when_newest_version_cuts_below_usage()
    {
        var tenantId = Guid.NewGuid();
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "ENT1", Name = "Plan",
            Visibility = PlanVisibility.Public, Status = PlanStatus.Published, CreatedAtUtc = Now,
        };
        SubscriptionPlanVersion Version(int number, decimal price) => new()
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = number, Name = "Plan",
            MonthlyPrice = price, AnnualPrice = price * 10, GracePeriodDays = 3,
            Status = PlanStatus.Draft, CreatedAtUtc = Now.AddDays(-40 + number),
            PublishedAtUtc = Now.AddDays(-40 + number), EffectiveAtUtc = Now.AddDays(-40 + number),
            Currency = "PKR",
        };
        var v1 = Version(1, 3000m);
        var v2 = Version(2, 1000m); // same plan, cheaper, fewer branches
        var feature = new SubscriptionFeature
        {
            Key = KnownEntitlementKeys.StoreMaxBranches, Name = "Branches",
            Type = EntitlementType.Numeric, Active = true, CreatedAtUtc = Now,
        };
        // One draft per plan (unique index) + published entitlements
        // immutable: seed each version draft, attach entitlements,
        // then publish, in sequence.
        _db.Plans.Add(plan);
        _db.Features.Add(feature);
        _db.PlanVersions.Add(v1);
        _db.PlanEntitlements.Add(
            new PlanEntitlement { PlanVersionId = v1.Id, FeatureKey = feature.Key, NumericValue = 5 });
        await _db.SaveChangesAsync();
        v1.Status = PlanStatus.Published;
        await _db.SaveChangesAsync();
        _db.PlanVersions.Add(v2);
        _db.PlanEntitlements.Add(
            new PlanEntitlement { PlanVersionId = v2.Id, FeatureKey = feature.Key, NumericValue = 1 });
        await _db.SaveChangesAsync();
        v2.Status = PlanStatus.Published;
        _db.Subscriptions.Add(new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id, PlanVersionId = v1.Id,
            Status = SubscriptionStatus.Active, BillingCycle = BillingCycle.Monthly,
            AgreedPrice = 3000m, Currency = "PKR", PlanNameSnapshot = "Plan", PlanVersionNumber = 1,
            GracePeriodDays = 3, StartsAtUtc = Now.AddDays(-31),
            CurrentPeriodStartsAtUtc = Now.AddDays(-31), CurrentPeriodEndsAtUtc = Now.AddHours(-1),
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        _usage.ActiveBranches = 3; // exceeds v2's limit of 1
        await _service.ProcessDueAsync(50);

        var after = await _db.Subscriptions.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(v1.Id, after.PlanVersionId); // held, not stranded
        Assert.True(after.CurrentPeriodEndsAtUtc > Now); // renewal still rolled
        Assert.True(await _db.AuditLogs.IgnoreQueryFilters().AnyAsync(
            x => x.TenantId == tenantId && x.Operation == "subscription.plan_change_blocked"));
    }

    private sealed class RecordingRls : IRlsSystemScope
    {
        public List<Guid> TenantScopes { get; } = new();
        public IDisposable EnterSystem() => new Noop();
        public IDisposable EnterTenant(Guid tenantId) { TenantScopes.Add(tenantId); return new Noop(); }
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    [Fact]
    public async Task Entitlement_reader_enters_the_explicit_tenants_rls_scope()
    {
        var rls = new RecordingRls();
        var reader = new SubscriptionEntitlementReader(_db, _time, rls);
        var tenantId = Guid.NewGuid();
        await reader.HasFeatureAsync(tenantId, KnownEntitlementKeys.OrderingWhatsApp);
        await reader.GetStateSummaryAsync(tenantId);
        await reader.GetStatusAsync(tenantId);
        Assert.Equal(new[] { tenantId, tenantId, tenantId }, rls.TenantScopes);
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
