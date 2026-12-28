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
/// MVP-01 / OB-13 launch-data checker: the read-only pass/fail list must
/// name every unset fail-closed key on a plan that would otherwise look
/// entitled, flag the documented placeholder seed prices until a
/// platform admin acknowledges them as real, and only call the
/// catalogue ready when features, a sellable plan with all twelve keys
/// explicitly set, confirmed prices and at least one active payment
/// method are present (further methods are warnings).
/// </summary>
public sealed class SubscriptionLaunchReadinessTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;
    // Versions are seeded as Draft (entitlements of a published version
    // are immutable by DbContext guard) and flipped to Published after
    // the first save — the same two-step the publish flow performs.
    private readonly List<SubscriptionPlanVersion> _pendingPublish = new();

    public SubscriptionLaunchReadinessTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private void SeedFeatures(params string[] omit)
    {
        foreach (var known in KnownEntitlementKeys.All.Where(k => !omit.Contains(k.Key)))
            _db.Features.Add(new SubscriptionFeature
            {
                Key = known.Key, Name = known.Name, Type = known.Type, Unit = known.Unit,
                PubliclyDisplayed = true, UnlimitedAllowed = known.UnlimitedAllowed,
                Active = true, CreatedAtUtc = _time.Now.UtcDateTime,
            });
    }

    private void SeedPlan(string code = "GROWTH", decimal monthly = 7500m, decimal annual = 75000m,
        Action<Dictionary<string, PlanEntitlement>>? tweak = null)
    {
        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = code, Name = "Growth",
            Visibility = PlanVisibility.Public, Status = PlanStatus.Published,
            CreatedAtUtc = _time.Now.UtcDateTime,
        };
        var version = new SubscriptionPlanVersion
        {
            Id = Guid.NewGuid(), PlanId = plan.Id, VersionNumber = 1, Name = "Growth",
            MonthlyPrice = monthly, AnnualPrice = annual, Currency = "PKR",
            TrialDays = 14, GracePeriodDays = 7, Status = PlanStatus.Draft,
            CreatedAtUtc = _time.Now.UtcDateTime,
            EffectiveAtUtc = _time.Now.UtcDateTime.AddDays(-1),
            PublishedAtUtc = _time.Now.UtcDateTime.AddDays(-1),
        };
        PlanEntitlement Bool(string key, bool on) => new()
            { PlanVersionId = version.Id, FeatureKey = key, BooleanValue = on };
        PlanEntitlement Num(string key, decimal value) => new()
            { PlanVersionId = version.Id, FeatureKey = key, NumericValue = value };
        var entitlements = new Dictionary<string, PlanEntitlement>
        {
            [KnownEntitlementKeys.StoreMaxBranches] = Num(KnownEntitlementKeys.StoreMaxBranches, 3),
            [KnownEntitlementKeys.StoreDigitalMenu] = Bool(KnownEntitlementKeys.StoreDigitalMenu, true),
            [KnownEntitlementKeys.OrderingDineIn] = Bool(KnownEntitlementKeys.OrderingDineIn, true),
            [KnownEntitlementKeys.OrderingTakeaway] = Bool(KnownEntitlementKeys.OrderingTakeaway, true),
            [KnownEntitlementKeys.OrderingWhatsApp] = Bool(KnownEntitlementKeys.OrderingWhatsApp, true),
            [KnownEntitlementKeys.OrderingDelivery] = Bool(KnownEntitlementKeys.OrderingDelivery, true),
            [KnownEntitlementKeys.StorefrontCustomization] = Bool(KnownEntitlementKeys.StorefrontCustomization, false),
            [KnownEntitlementKeys.StoreCustomDomain] = Bool(KnownEntitlementKeys.StoreCustomDomain, false),
            [KnownEntitlementKeys.StoreMaxEmployeesPerBranch] = Num(KnownEntitlementKeys.StoreMaxEmployeesPerBranch, 5),
            [KnownEntitlementKeys.DeliveryMaxZonesPerBranch] = Num(KnownEntitlementKeys.DeliveryMaxZonesPerBranch, 4),
            // 2026-12-20 keys: explicit values, as launch readiness
            // requires (an explicit off is a real plan choice).
            [KnownEntitlementKeys.ReportsAdvanced] = Bool(KnownEntitlementKeys.ReportsAdvanced, true),
            [KnownEntitlementKeys.CatalogDeals] = Bool(KnownEntitlementKeys.CatalogDeals, true),
            // 2026-12-21 key: explicit value, same launch rule.
            [KnownEntitlementKeys.NotificationsPushAlerts] = Bool(KnownEntitlementKeys.NotificationsPushAlerts, true),
            // D-175 key: explicit off (Basic does not include the
            // kitchen board), same launch rule.
            [KnownEntitlementKeys.KitchenDisplay] = Bool(KnownEntitlementKeys.KitchenDisplay, false),
        };
        tweak?.Invoke(entitlements);
        foreach (var row in entitlements.Values) version.Entitlements.Add(row);
        plan.Versions.Add(version);
        _db.Plans.Add(plan);
        _pendingPublish.Add(version);
    }

    private void SeedInstructions(bool jazzCashActive = true,
        bool easypaisaActive = true, bool bankActive = true)
    {
        foreach (var (method, active) in new[]
                 {
                     ("BankTransfer", bankActive), ("JazzCash", jazzCashActive),
                     ("Easypaisa", easypaisaActive),
                 })
            _db.PaymentInstructions.Add(new PaymentInstruction
            {
                Id = Guid.NewGuid(), Method = method, AccountTitle = "Dastarkhwan",
                AccountNumber = "03001234567", Active = active,
                UpdatedAtUtc = _time.Now.UtcDateTime,
            });
    }

    private async Task<LaunchReadinessDto> CheckAsync()
    {
        await _db.SaveChangesAsync();
        foreach (var version in _pendingPublish) version.Status = PlanStatus.Published;
        _pendingPublish.Clear();
        await _db.SaveChangesAsync();
        var result = await _service.GetLaunchReadinessAsync();
        Assert.True(result.IsSuccess, result.Failure?.Message);
        return result.Value!;
    }

    // D-175: launch also requires an eligible default plan version.
    private async Task SetDefaultAsync()
    {
        await _db.SaveChangesAsync();
        foreach (var version in _pendingPublish) version.Status = PlanStatus.Published;
        _pendingPublish.Clear();
        await _db.SaveChangesAsync();
        var plan = await _db.Plans.AsNoTracking().Include(x => x.Versions)
            .OrderBy(x => x.Code).FirstAsync();
        var chosen = plan.Versions.OrderByDescending(x => x.VersionNumber).First();
        var set = await _service.SetDefaultPlanAsync(new SetDefaultPlanRequest(
            plan.Id, "launch default", null, chosen.Id));
        Assert.True(set.IsSuccess, set.Failure?.Message);
    }

    private static LaunchCheckDto Check(LaunchReadinessDto dto, string code)
        => dto.Checks.Single(x => x.Code == code);

    [Fact]
    public async Task Empty_catalogue_fails_every_leg_by_name()
    {
        var dto = await CheckAsync();
        Assert.False(dto.Ready);
        var features = Check(dto, "features.catalogue");
        Assert.False(features.Passed);
        Assert.Contains("store.max_employees_per_branch", features.Detail);
        Assert.Contains("delivery.max_zones_per_branch", features.Detail);
        Assert.Contains("store.custom_domain", features.Detail);
        Assert.False(Check(dto, "plans.published").Passed);
        Assert.Contains("No plans exist", Check(dto, "plans.published").Detail);
        foreach (var method in new[] { "BankTransfer", "JazzCash", "Easypaisa" })
        {
            // No usable method at all: hard failures, not warnings.
            Assert.False(Check(dto, $"payment-instructions.{method}").Passed);
            Assert.False(Check(dto, $"payment-instructions.{method}").Warning);
        }
    }

    [Fact]
    public async Task Complete_catalogue_is_ready_with_values_spelled_out()
    {
        SeedFeatures();
        SeedPlan();
        SeedInstructions();
        await SetDefaultAsync();
        var dto = await CheckAsync();
        Assert.True(dto.Ready, string.Join(" | ", dto.Checks.Where(x => !x.Passed).Select(x => x.Detail)));
        Assert.All(dto.Checks, x => Assert.True(x.Passed, x.Detail));
        var entitlements = Check(dto, "plan.GROWTH.entitlements");
        Assert.Contains("Branches: 3", entitlements.Detail);
        Assert.Contains("Employees per branch: 5", entitlements.Detail);
        Assert.Contains("Delivery areas per branch: 4", entitlements.Detail);
        Assert.Contains("Your own web address: off", entitlements.Detail);
        Assert.Contains("PKR 7500/month", Check(dto, "plan.GROWTH.price").Detail);
    }

    [Fact]
    public async Task Unset_keys_zero_limits_and_placeholder_price_are_named()
    {
        SeedFeatures();
        // STARTER at its documented placeholder seed price, missing the
        // employees/zones keys entirely and granting 0 branches.
        SeedPlan(code: "STARTER", monthly: 2999m, annual: 29990m, tweak: rows =>
        {
            rows.Remove(KnownEntitlementKeys.StoreMaxEmployeesPerBranch);
            rows.Remove(KnownEntitlementKeys.DeliveryMaxZonesPerBranch);
            rows[KnownEntitlementKeys.StoreMaxBranches].NumericValue = 0;
        });
        SeedInstructions(jazzCashActive: false);
        var dto = await CheckAsync();
        Assert.False(dto.Ready);
        Assert.True(Check(dto, "features.catalogue").Passed);
        Assert.True(Check(dto, "plans.published").Passed);
        var entitlements = Check(dto, "plan.STARTER.entitlements");
        Assert.False(entitlements.Passed);
        Assert.Contains("store.max_employees_per_branch", entitlements.Detail);
        Assert.Contains("delivery.max_zones_per_branch", entitlements.Detail);
        Assert.Contains("is 0", entitlements.Detail);
        var price = Check(dto, "plan.STARTER.price");
        Assert.False(price.Passed);
        Assert.Contains("placeholder", price.Detail);
        Assert.Equal("STARTER", price.AcknowledgePlanCode);
        // Bank + Easypaisa are active, so switched-off JazzCash is a
        // non-blocking warning, not a launch failure.
        var jazzCash = Check(dto, "payment-instructions.JazzCash");
        Assert.False(jazzCash.Passed);
        Assert.True(jazzCash.Warning);
        Assert.Contains("switched off", jazzCash.Detail);
        Assert.Contains("does not block launch", jazzCash.Detail);
        Assert.True(Check(dto, "payment-instructions.BankTransfer").Passed);
    }

    [Fact]
    public async Task Delivery_on_with_zero_zones_and_no_channel_fail_usability()
    {
        SeedFeatures();
        SeedPlan(tweak: rows =>
        {
            rows[KnownEntitlementKeys.DeliveryMaxZonesPerBranch].NumericValue = 0;
            foreach (var key in new[]
                     {
                         KnownEntitlementKeys.OrderingDineIn, KnownEntitlementKeys.OrderingTakeaway,
                         KnownEntitlementKeys.OrderingWhatsApp,
                     })
                rows[key].BooleanValue = false;
        });
        SeedInstructions();
        var dto = await CheckAsync();
        var entitlements = Check(dto, "plan.GROWTH.entitlements");
        Assert.False(entitlements.Passed);
        Assert.Contains("Delivery areas per branch", entitlements.Detail);
        Assert.False(dto.Ready);
    }

    [Fact]
    public async Task Acknowledged_placeholder_prices_pass_and_are_audited()
    {
        SeedFeatures();
        // STARTER at its placeholder seed pair, everything else complete,
        // and only ONE payment method active (bank transfer).
        SeedPlan(code: "STARTER", monthly: 2999m, annual: 29990m);
        SeedInstructions(jazzCashActive: false, easypaisaActive: false);
        await SetDefaultAsync();
        var before = await CheckAsync();
        Assert.False(before.Ready);
        Assert.Equal("STARTER", Check(before, "plan.STARTER.price").AcknowledgePlanCode);
        Assert.True(Check(before, "payment-instructions.JazzCash").Warning);
        Assert.True(Check(before, "payment-instructions.Easypaisa").Warning);

        var ack = await _service.AcknowledgePlanPricesAsync("STARTER");
        Assert.True(ack.IsSuccess, ack.Failure?.Message);
        var dto = ack.Value!;
        // One active payment method + acknowledged prices = ready;
        // the other methods stay visible as warnings.
        Assert.True(dto.Ready,
            string.Join(" | ", dto.Checks.Where(x => !x.Passed && !x.Warning).Select(x => x.Detail)));
        var price = Check(dto, "plan.STARTER.price");
        Assert.True(price.Passed);
        Assert.Null(price.AcknowledgePlanCode);
        Assert.Contains("confirmed as the real prices", price.Detail);
        // IgnoreQueryFilters: the acknowledgement is a platform audit row
        // (TenantId = null), which the audit set's fail-closed tenant
        // filter hides from every ordinary context — the same bypass the
        // service's acknowledgement lookup needs.
        Assert.Contains(_db.AuditLogs.IgnoreQueryFilters(), x => x.Operation == "plan.price_confirmed"
            && x.EntityType == "plan-version");

        // Idempotent: acknowledging again adds no second audit row.
        var again = await _service.AcknowledgePlanPricesAsync("starter");
        Assert.True(again.IsSuccess, again.Failure?.Message);
        Assert.True(again.Value!.Ready);
        Assert.Single(_db.AuditLogs.IgnoreQueryFilters()
            .Where(x => x.Operation == "plan.price_confirmed"));
    }

    [Fact]
    public async Task Acknowledge_refuses_non_placeholder_and_unknown_plans()
    {
        SeedFeatures();
        SeedPlan(); // GROWTH at real (non-seed) prices
        SeedInstructions();
        await CheckAsync();
        var real = await _service.AcknowledgePlanPricesAsync("GROWTH");
        Assert.False(real.IsSuccess);
        Assert.Contains("nothing to acknowledge", real.Failure!.Message);
        var unknown = await _service.AcknowledgePlanPricesAsync("NOPE");
        Assert.False(unknown.IsSuccess);
        Assert.Equal(404, unknown.Failure!.HttpStatus);
    }

    [Fact]
    public async Task Caller_without_platform_permission_is_refused()
    {
        var denied = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker());
        var result = await denied.GetLaunchReadinessAsync();
        Assert.False(result.IsSuccess);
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
