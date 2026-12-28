using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Persistence;
using CoreKit.Subscription.Services;
using CoreKit.Subscription.Tests.Support;
using CoreKit.Tenant.Abstractions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// OB-09 (field-level validation errors, additive) + OB-10 (plain
/// entitlement names/units from the registry; public plan list never
/// price-less/unbuyable).
/// </summary>
public sealed class Ob09Ob10FieldErrorsAndPlainNamesTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;

    public Ob09Ob10FieldErrorsAndPlainNamesTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Multi_error_form_returns_every_field_error_and_keeps_first_message()
    {
        var result = await _service.CreatePlanAsync(new CreatePlanRequest(
            null, "  ", null, PlanVisibility.Public, -1, false, -5m, 100m, "PKR", 0, 3,
            Array.Empty<EntitlementInput>()));

        Assert.False(result.IsSuccess);
        Assert.Equal("subscription.validation", result.Failure!.Code);
        // First-error compatibility: detail is still the first message.
        Assert.Equal(result.Failure.FieldErrors![0].Message, result.Failure.Message);
        var fields = result.Failure.FieldErrors.Select(e => e.Field).ToArray();
        Assert.Contains("name", fields);
        Assert.Contains("displayOrder", fields);
        Assert.Contains("monthlyPrice", fields);
        Assert.All(result.Failure.FieldErrors, e => Assert.False(string.IsNullOrWhiteSpace(e.Message)));
    }

    [Fact]
    public async Task Public_list_excludes_future_only_plan_platform_list_keeps_it()
    {
        await AddFeaturesAsync();
        var future = await CreatePlanAsync("FUTURE");
        var published = await _service.PublishAsync(future.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime.AddDays(7)));
        Assert.True(published.IsSuccess, published.Failure?.Code);

        // No effective version yet: public list must not show a
        // price-less, unbuyable card.
        Assert.Empty((await _service.ListPlansAsync(false, 1, 10)).Items);
        // Platform list still shows it, with its future effective date.
        var platform = Assert.Single((await _service.ListPlansAsync(true, 1, 10)).Items);
        Assert.NotNull(platform.PublishedVersionEffectiveAtUtc);
        Assert.True(platform.PublishedVersionEffectiveAtUtc > _time.Now.UtcDateTime);

        // Once effective, it appears publicly with a price.
        _time.Now = _time.Now.AddDays(8);
        var publicPlan = Assert.Single((await _service.ListPlansAsync(false, 1, 10)).Items);
        Assert.NotNull(publicPlan.MonthlyPrice);
        Assert.NotNull(publicPlan.PublishedVersionId);
    }

    [Fact]
    public async Task Plan_entitlements_carry_plain_name_unit_and_type_without_client_mapping()
    {
        await AddFeaturesAsync();
        var plan = await CreatePlanAsync("PLAIN");
        Assert.True((await _service.PublishAsync(plan.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime))).IsSuccess);

        var publicPlan = Assert.Single((await _service.ListPlansAsync(false, 1, 10)).Items);
        // Catalogue name was the raw key and unit was blank: registry
        // plain words must be stamped instead.
        var branches = publicPlan.Entitlements.Single(e => e.FeatureKey == "store.max_branches");
        Assert.Equal("Branches", branches.FeatureName);
        Assert.Equal("branches", branches.Unit);
        Assert.Equal(EntitlementType.Numeric, branches.Type);
        // A real catalogue name still wins.
        var menu = publicPlan.Entitlements.Single(e => e.FeatureKey == "store.digital_menu");
        Assert.Equal("Digital menu", menu.FeatureName);
        Assert.Equal(EntitlementType.Boolean, menu.Type);
    }

    [Fact]
    public async Task Current_summary_and_effective_entitlement_carry_plain_words()
    {
        await AddFeaturesAsync();
        var plan = await CreatePlanAsync("CURRENT");
        var published = await _service.PublishAsync(plan.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Code);

        _tenant.Id = Guid.NewGuid();
        var requested = await _service.AssignAsync(new AssignSubscriptionRequest(_tenant.Id!.Value, published.Value!.PublishedVersionId!.Value, BillingCycle.Monthly, TrialDays: 0));
        Assert.True(requested.IsSuccess, requested.Failure?.Code);
        var branches = requested.Value!.Entitlements.Single(e => e.FeatureKey == "store.max_branches");
        Assert.Equal("Branches", branches.FeatureName);
        Assert.Equal("branches", branches.Unit);
        Assert.Equal(EntitlementType.Numeric, branches.Type);

        // Even before payment (not entitled), the effective read names
        // the feature in plain words.
        var reader = new SubscriptionEntitlementReader(_db, _time);
        var effective = await reader.GetEntitlementAsync(_tenant.Id.Value, "store.max_branches");
        Assert.Equal("Branches", effective.DisplayName);
        Assert.Equal("branches", effective.Unit);
    }

    private async Task AddFeaturesAsync()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);
        // Name typed as the raw key, no unit: the OB-10 fallback case.
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.max_branches", "store.max_branches", null,
                EntitlementType.Numeric, Unit: null, UnlimitedAllowed: true)))).IsSuccess);
    }

    private async Task<SubscriptionResult<PlanDto>> CreatePlanAsync(string code)
    {
        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        return await _service.CreatePlanAsync(new CreatePlanRequest(code, $"Plan {code}", null,
            PlanVisibility.Public, 1, false, 1000m, 10000m, "PKR", 0, 3,
            PlanFixture.Complete(new[]
            {
                new EntitlementInput("store.digital_menu", true),
                new EntitlementInput("store.max_branches", NumericValue: 3),
            })));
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
