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
/// P1-1 regression (independent review): SubscriptionExpired/
/// Suspended billing push and security push were dead even with
/// notifications.push_alerts ON, because the general entitlement
/// reader excludes Expired/Suspended/Cancelled and past-grace
/// episodes. The narrow Notifications leg reads the plan/override
/// VALUE on the current episode including lapsed ones — these tests
/// run the REAL SubscriptionEntitlementReader over seeded episodes
/// (the fake in Notifications.Tests masked exactly this), and pin
/// that the general reader is NOT weakened.
/// Sandbox SQLite evidence.
/// </summary>
public sealed class NotificationsEntitlementReaderTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTime _time = new()
    {
        Now = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero),
    };
    private DateTime Now => _time.Now.UtcDateTime;
    private const string Key = KnownEntitlementKeys.NotificationsPushAlerts;

    public NotificationsEntitlementReaderTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(
            _testDb.Builder<SubscriptionDbContext>(_connection).Options, new TestTenant());
        _db.Database.EnsureCreated();
        _db.Features.Add(new SubscriptionFeature
        {
            Key = Key, Name = "Phone alerts", Type = EntitlementType.Boolean,
            Active = true, CreatedAtUtc = Now,
        });
        _db.SaveChanges();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private SubscriptionEntitlementReader Reader() => new(_db, _time);

    /// <summary>Seed one episode on its own plan version carrying the
    /// given plan value (null = unset). Returns the subscription.</summary>
    private async Task<TenantSubscription> SeedEpisodeAsync(
        Guid tenantId, SubscriptionStatus status, bool? planValue,
        DateTime? startsAt = null, DateTime? periodEnds = null,
        DateTime? graceEnds = null, DateTime? cancelAt = null, int graceDays = 3)
    {
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "P" + Guid.NewGuid().ToString("N")[..8],
            Name = "Plan", Visibility = PlanVisibility.Public,
            Status = PlanStatus.Published, CreatedAtUtc = Now,
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1, Name = "Plan",
            MonthlyPrice = 1000m, AnnualPrice = 10000m, GracePeriodDays = graceDays,
            Status = PlanStatus.Draft, CreatedAtUtc = Now.AddDays(-60), Currency = "PKR",
        };
        _db.Plans.Add(plan);
        _db.PlanVersions.Add(version);
        if (planValue is { } value)
            _db.PlanEntitlements.Add(new PlanEntitlement
            {
                PlanVersionId = version.Id, FeatureKey = Key, BooleanValue = value,
            });
        var subscription = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = plan.Id,
            PlanVersionId = version.Id, Status = status,
            BillingCycle = BillingCycle.Monthly, AgreedPrice = 1000m,
            Currency = "PKR", PlanNameSnapshot = "Plan", PlanVersionNumber = 1,
            GracePeriodDays = graceDays,
            StartsAtUtc = startsAt ?? Now.AddDays(-40),
            CurrentPeriodStartsAtUtc = startsAt ?? Now.AddDays(-40),
            CurrentPeriodEndsAtUtc = periodEnds ?? Now.AddDays(-10),
            GraceEndsAtUtc = graceEnds,
            CancelAtUtc = cancelAt,
        };
        _db.Subscriptions.Add(subscription);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return subscription;
    }

    [Theory]
    [InlineData(SubscriptionStatus.Expired)]
    [InlineData(SubscriptionStatus.Suspended)]
    public async Task Lapsed_episode_with_value_on_sends_but_general_reader_still_denies(
        SubscriptionStatus status)
    {
        var tenantId = Guid.NewGuid();
        await SeedEpisodeAsync(tenantId, status, planValue: true);
        var reader = Reader();
        Assert.True(await reader.HasFeatureForNotificationsAsync(tenantId, Key));
        // The general entitlement reader is unchanged: no operational
        // entitlement leaks through the notifications leg.
        Assert.False(await reader.HasFeatureAsync(tenantId, Key));
    }

    [Fact]
    public async Task Past_grace_and_unswept_expired_episodes_with_value_on_send()
    {
        var pastDue = Guid.NewGuid();
        await SeedEpisodeAsync(pastDue, SubscriptionStatus.PastDue, planValue: true,
            graceEnds: Now.AddDays(-1));
        Assert.True(await Reader().HasFeatureForNotificationsAsync(pastDue, Key));
        Assert.False(await Reader().HasFeatureAsync(pastDue, Key));

        // Active row whose period + grace already passed (sweep has
        // not run): effectively expired, value still answers.
        var unswept = Guid.NewGuid();
        await SeedEpisodeAsync(unswept, SubscriptionStatus.Active, planValue: true,
            periodEnds: Now.AddDays(-10), graceDays: 3);
        Assert.True(await Reader().HasFeatureForNotificationsAsync(unswept, Key));
        Assert.False(await Reader().HasFeatureAsync(unswept, Key));
    }

    [Theory]
    [InlineData(SubscriptionStatus.Expired, false)]
    [InlineData(SubscriptionStatus.Suspended, false)]
    [InlineData(SubscriptionStatus.Expired, null)]
    [InlineData(SubscriptionStatus.Cancelled, true)]
    public async Task Off_unset_and_cancelled_fail_closed(
        SubscriptionStatus status, bool? planValue)
    {
        var tenantId = Guid.NewGuid();
        await SeedEpisodeAsync(tenantId, status, planValue);
        Assert.False(await Reader().HasFeatureForNotificationsAsync(tenantId, Key));
    }

    [Fact]
    public async Task No_episode_and_unswept_cancellation_fail_closed()
    {
        Assert.False(await Reader().HasFeatureForNotificationsAsync(Guid.NewGuid(), Key));

        var tenantId = Guid.NewGuid();
        await SeedEpisodeAsync(tenantId, SubscriptionStatus.Active, planValue: true,
            periodEnds: Now.AddDays(10), cancelAt: Now.AddHours(-1));
        Assert.False(await Reader().HasFeatureForNotificationsAsync(tenantId, Key));
    }

    [Fact]
    public async Task Override_wins_over_plan_value_on_lapsed_episode()
    {
        var offTenant = Guid.NewGuid();
        var offSub = await SeedEpisodeAsync(
            offTenant, SubscriptionStatus.Expired, planValue: true);
        _db.Overrides.Add(new SubscriptionOverride
        {
            SubscriptionId = offSub.Id, FeatureKey = Key, BooleanValue = false,
            UpdatedBy = Guid.NewGuid(), UpdatedAtUtc = Now,
        });
        var onTenant = Guid.NewGuid();
        var onSub = await SeedEpisodeAsync(
            onTenant, SubscriptionStatus.Suspended, planValue: false);
        _db.Overrides.Add(new SubscriptionOverride
        {
            SubscriptionId = onSub.Id, FeatureKey = Key, BooleanValue = true,
            UpdatedBy = Guid.NewGuid(), UpdatedAtUtc = Now,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        Assert.False(await Reader().HasFeatureForNotificationsAsync(offTenant, Key));
        Assert.True(await Reader().HasFeatureForNotificationsAsync(onTenant, Key));
    }

    [Fact]
    public async Task Inactive_feature_fails_closed()
    {
        var tenantId = Guid.NewGuid();
        await SeedEpisodeAsync(tenantId, SubscriptionStatus.Expired, planValue: true);
        var feature = await _db.Features.SingleAsync(f => f.Key == Key);
        feature.Active = false;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.False(await Reader().HasFeatureForNotificationsAsync(tenantId, Key));
    }

    [Fact]
    public async Task Episode_selection_live_beats_future_pending_restart_beats_lapsed()
    {
        // The schema allows only one Pending/Trialing/Active/
        // PastDue/Suspended episode per tenant, so a live episode
        // never coexists with a Pending renewal. A lone Pending
        // episode (payment due) answers from its plan value.
        var pending = Guid.NewGuid();
        await SeedEpisodeAsync(pending, SubscriptionStatus.Pending, planValue: true,
            startsAt: Now.AddDays(-1), periodEnds: Now.AddDays(29));
        Assert.True(await Reader().HasFeatureForNotificationsAsync(pending, Key));

        // Lapsed Expired ON + restart Pending OFF: the restart
        // episode is current, its OFF value decides.
        var restart = Guid.NewGuid();
        await SeedEpisodeAsync(restart, SubscriptionStatus.Expired, planValue: true,
            startsAt: Now.AddDays(-70), periodEnds: Now.AddDays(-40));
        await SeedEpisodeAsync(restart, SubscriptionStatus.Pending, planValue: false,
            startsAt: Now.AddDays(-1), periodEnds: Now.AddDays(29));
        Assert.False(await Reader().HasFeatureForNotificationsAsync(restart, Key));
    }

    /// <summary>P2-1 regression (re-review): status-ranked selection
    /// ranks Cancelled last, so an older Expired episode with the
    /// value ON shadowed a newer Cancelled episode and billing/
    /// security push kept sending after cancellation. The newest
    /// episode overall decides cancellation, time-first.</summary>
    [Fact]
    public async Task Newest_cancelled_episode_not_shadowed_by_older_expired_on()
    {
        var tenantId = Guid.NewGuid();
        await SeedEpisodeAsync(tenantId, SubscriptionStatus.Expired, planValue: true,
            startsAt: Now.AddDays(-70), periodEnds: Now.AddDays(-40));
        // Newer episode, cancelled, value ON on its own plan too —
        // neither episode may answer.
        await SeedEpisodeAsync(tenantId, SubscriptionStatus.Cancelled, planValue: true,
            startsAt: Now.AddDays(-5), periodEnds: Now.AddDays(25));
        Assert.False(await Reader().HasFeatureForNotificationsAsync(tenantId, Key));

        // Same veto via an unswept CancelAtUtc already passed on the
        // newest episode, older Suspended ON behind it.
        var unswept = Guid.NewGuid();
        await SeedEpisodeAsync(unswept, SubscriptionStatus.Suspended, planValue: true,
            startsAt: Now.AddDays(-70), periodEnds: Now.AddDays(-40));
        await SeedEpisodeAsync(unswept, SubscriptionStatus.Expired, planValue: true,
            startsAt: Now.AddDays(-5), periodEnds: Now.AddDays(-1),
            cancelAt: Now.AddHours(-1));
        Assert.False(await Reader().HasFeatureForNotificationsAsync(unswept, Key));

        // A restart AFTER a cancellation is not vetoed by it: the
        // newest episode is the Pending restart, its ON value sends.
        var restarted = Guid.NewGuid();
        await SeedEpisodeAsync(restarted, SubscriptionStatus.Cancelled, planValue: true,
            startsAt: Now.AddDays(-70), periodEnds: Now.AddDays(-40));
        await SeedEpisodeAsync(restarted, SubscriptionStatus.Pending, planValue: true,
            startsAt: Now.AddDays(-1), periodEnds: Now.AddDays(29));
        Assert.True(await Reader().HasFeatureForNotificationsAsync(restarted, Key));
    }

    /// <summary>P2-2: the leg is restricted inside the reader to
    /// notifications.push_alerts — another key configured ON (and
    /// genuinely granted by the general reader on a live episode)
    /// still answers false through this leg.</summary>
    [Fact]
    public async Task Other_entitlement_keys_refused_by_notifications_leg()
    {
        var tenantId = Guid.NewGuid();
        var subscription = await SeedEpisodeAsync(
            tenantId, SubscriptionStatus.Active, planValue: true,
            startsAt: Now.AddDays(-5), periodEnds: Now.AddDays(25));
        _db.Features.Add(new SubscriptionFeature
        {
            Key = KnownEntitlementKeys.CatalogDeals, Name = "Deals",
            Type = EntitlementType.Boolean, Active = true, CreatedAtUtc = Now,
        });
        _db.PlanEntitlements.Add(new PlanEntitlement
        {
            PlanVersionId = subscription.PlanVersionId,
            FeatureKey = KnownEntitlementKeys.CatalogDeals, BooleanValue = true,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var reader = Reader();
        // Configured ON and live: the general reader grants it…
        Assert.True(await reader.HasFeatureAsync(
            tenantId, KnownEntitlementKeys.CatalogDeals));
        // …but the Notifications leg refuses every key but its own.
        Assert.False(await reader.HasFeatureForNotificationsAsync(
            tenantId, KnownEntitlementKeys.CatalogDeals));
        Assert.False(await reader.HasFeatureForNotificationsAsync(
            tenantId, "ordering.delivery"));
        Assert.True(await reader.HasFeatureForNotificationsAsync(tenantId, Key));
    }

    private sealed class TestTenant : ICurrentTenant
    {
        public Guid? Id { get; set; }
        public bool IsResolved => Id.HasValue;
        public Guid RequiredId => Id ?? throw new TenantNotResolvedException();
        public IDisposable Change(Guid? tenantId)
        {
            var previous = Id; Id = tenantId;
            return new Restore(this, previous);
        }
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
