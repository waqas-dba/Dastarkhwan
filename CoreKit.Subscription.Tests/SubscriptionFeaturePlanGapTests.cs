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
/// Feature/plan gap program (owner-authorized 2026-12-11): the
/// known-entitlement-key registry is the single source of truth for keys
/// application code reads; unknown keys need explicit acknowledgement;
/// kind mismatches against the registry are hard refusals on create and
/// update; features delete only while unused and report their usage;
/// a mandatory Numeric limit of 0 does not satisfy the mandate; feature
/// and plan lists search as well as page.
/// </summary>
public sealed class SubscriptionFeaturePlanGapTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;

    public SubscriptionFeaturePlanGapTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Known_keys_registry_lists_exactly_the_consumed_keys_with_kinds()
    {
        var result = await _service.ListKnownEntitlementKeysAsync();
        Assert.True(result.IsSuccess);
        var byKey = result.Value!.ToDictionary(x => x.Key);
        Assert.Equal(9, byKey.Count); // + store.max_employees_per_branch (D-154)
        Assert.Equal(EntitlementType.Numeric, byKey["store.max_branches"].Type);
        Assert.Equal(EntitlementType.Numeric, byKey["store.max_employees_per_branch"].Type);
        foreach (var key in new[]
                 {
                     "ordering.dine_in", "ordering.takeaway", "ordering.whatsapp",
                     "ordering.delivery", "store.digital_menu", "storefront.customization",
                     "store.custom_domain"
                 })
            Assert.Equal(EntitlementType.Boolean, byKey[key].Type);
        Assert.All(result.Value!, x =>
        {
            Assert.False(string.IsNullOrWhiteSpace(x.Purpose));
            Assert.False(string.IsNullOrWhiteSpace(x.Group));
        });
    }

    [Fact]
    public async Task Unknown_key_is_refused_without_acknowledgement_and_created_with_it()
    {
        var refused = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.delivrey", "Delivery (typo)", null, EntitlementType.Boolean)));
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.feature_key_unknown", refused.Failure!.Code);
        Assert.Equal(400, refused.Failure.HttpStatus);
        Assert.Contains("acknowledgeUnknownKey", refused.Failure.Message);

        var acknowledged = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("loyalty.points", "Loyalty points", null, EntitlementType.Numeric, "points"),
            AcknowledgeUnknownKey: true));
        Assert.True(acknowledged.IsSuccess);
        Assert.False(acknowledged.Value!.IsKnownKey);
    }

    [Fact]
    public async Task Known_key_with_wrong_kind_is_refused_on_create_and_update()
    {
        var wrongKind = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.delivery", "Delivery", null, EntitlementType.Numeric, "orders")));
        Assert.False(wrongKind.IsSuccess);
        Assert.Equal("subscription.feature_kind_mismatch", wrongKind.Failure!.Code);
        Assert.Equal(409, wrongKind.Failure.HttpStatus);

        var created = await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.delivery", "Delivery", null, EntitlementType.Boolean)));
        Assert.True(created.IsSuccess);
        Assert.True(created.Value!.IsKnownKey);

        // An edit asserting a different kind is refused; kind never changes.
        var edit = await _service.UpdateFeatureAsync("ordering.delivery",
            new UpdateFeatureRequest("Delivery ordering", null, Type: EntitlementType.Numeric));
        Assert.False(edit.IsSuccess);
        Assert.Equal("subscription.feature_kind_mismatch", edit.Failure!.Code);

        // A legacy row stored with the wrong kind cannot be edited into
        // respectability either.
        _db.Features.Add(new SubscriptionFeature
        {
            Key = "store.max_branches", Name = "Branches", Type = EntitlementType.Boolean,
            PubliclyDisplayed = true, Active = true, CreatedAtUtc = _time.Now.UtcDateTime
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var legacyEdit = await _service.UpdateFeatureAsync("store.max_branches",
            new UpdateFeatureRequest("Branches", null));
        Assert.False(legacyEdit.IsSuccess);
        Assert.Equal("subscription.feature_kind_mismatch", legacyEdit.Failure!.Code);
    }

    [Fact]
    public async Task Delete_unused_feature_succeeds_and_used_feature_is_refused_naming_usage()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.delivery", "Delivery", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("custom.flag", "Custom", null, EntitlementType.Boolean),
            AcknowledgeUnknownKey: true))).IsSuccess);

        var plan = await _service.CreatePlanAsync(PlanRequest("GROWTH",
            new[] { new EntitlementInput("ordering.delivery", true) }));
        Assert.True(plan.IsSuccess);

        var refused = await _service.DeleteFeatureAsync("ordering.delivery");
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.feature_in_use", refused.Failure!.Code);
        Assert.Equal(409, refused.Failure.HttpStatus);
        Assert.Contains("GROWTH", refused.Failure.Message);

        var deleted = await _service.DeleteFeatureAsync("custom.flag");
        Assert.True(deleted.IsSuccess);
        Assert.Equal("subscription.not_found",
            (await _service.GetFeatureAsync("custom.flag")).Failure!.Code);
        Assert.Equal("subscription.not_found",
            (await _service.DeleteFeatureAsync("custom.flag")).Failure!.Code);
    }

    [Fact]
    public async Task Delete_refuses_a_feature_referenced_only_by_a_tenant_override()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("custom.flag", "Custom", null, EntitlementType.Boolean),
            AcknowledgeUnknownKey: true))).IsSuccess);
        var plan = await _service.CreatePlanAsync(PlanRequest("BASE", Array.Empty<EntitlementInput>()));
        Assert.True(plan.IsSuccess);
        var published = await _service.PublishAsync(plan.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);
        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, published.Value!.PublishedVersionId!.Value, BillingCycle.Monthly,
            Overrides: new[] { new EntitlementInput("custom.flag", true) }));
        Assert.True(assigned.IsSuccess);

        var refused = await _service.DeleteFeatureAsync("custom.flag");
        Assert.False(refused.IsSuccess);
        Assert.Equal("subscription.feature_in_use", refused.Failure!.Code);
        Assert.Contains("override", refused.Failure.Message);
    }

    [Fact]
    public async Task Feature_list_and_detail_carry_plan_and_override_usage()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.delivery", "Delivery", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("ordering.takeaway", "Takeaway", null, EntitlementType.Boolean)))).IsSuccess);
        Assert.True((await _service.CreatePlanAsync(PlanRequest("ALPHA",
            new[] { new EntitlementInput("ordering.delivery", true) }))).IsSuccess);
        Assert.True((await _service.CreatePlanAsync(PlanRequest("BETA",
            new[]
            {
                new EntitlementInput("ordering.delivery", true),
                new EntitlementInput("ordering.takeaway", true)
            }))).IsSuccess);

        var list = await _service.ListFeaturesAsync(1, 10);
        var delivery = list.Items.Single(x => x.Key == "ordering.delivery");
        Assert.Equal(2, delivery.PlanUsageCount);
        Assert.Equal(new[] { "ALPHA", "BETA" }, delivery.PlanUsage!.Select(x => x.Code).ToArray());
        Assert.Equal(0, delivery.OverrideUsageCount);
        Assert.True(delivery.IsKnownKey);
        var takeaway = list.Items.Single(x => x.Key == "ordering.takeaway");
        Assert.Equal(1, takeaway.PlanUsageCount);

        var detail = await _service.GetFeatureAsync("ordering.delivery");
        Assert.True(detail.IsSuccess);
        Assert.Equal(2, detail.Value!.PlanUsageCount);
    }

    [Fact]
    public async Task Mandatory_numeric_zero_blocks_assign_request_and_override()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.max_branches", "Branches", null, EntitlementType.Numeric, "branches",
                UnlimitedAllowed: true, Mandatory: true)))).IsSuccess);

        // A version published before the mandate (direct data): its stated
        // limit of 0 must not satisfy assignment or a tenant plan request.
        var zeroPlan = await _service.CreatePlanAsync(PlanRequest("ZERO",
            new[] { new EntitlementInput("store.max_branches", NumericValue: 0) }));
        Assert.True(zeroPlan.IsSuccess);
        var publishZero = await _service.PublishAsync(zeroPlan.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.False(publishZero.IsSuccess);
        Assert.Equal("subscription.mandatory_feature_missing", publishZero.Failure!.Code);

        var goodPlan = await _service.CreatePlanAsync(PlanRequest("GOOD",
            new[] { new EntitlementInput("store.max_branches", NumericValue: 2) }));
        Assert.True(goodPlan.IsSuccess);
        var published = await _service.PublishAsync(goodPlan.Value!.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess);

        // Override down to 0 is switching the mandatory feature off.
        var tenantId = Guid.NewGuid();
        var assigned = await _service.AssignAsync(new AssignSubscriptionRequest(
            tenantId, published.Value!.PublishedVersionId!.Value, BillingCycle.Monthly));
        Assert.True(assigned.IsSuccess);
        var overrideZero = await _service.SetOverridesAsync(tenantId,
            new[] { new EntitlementInput("store.max_branches", NumericValue: 0) },
            new ChangeSubscriptionRequest("test"));
        Assert.False(overrideZero.IsSuccess);
        Assert.Equal("subscription.invalid_override", overrideZero.Failure!.Code);
    }

    [Fact]
    public async Task Feature_and_plan_lists_search_and_page()
    {
        foreach (var (key, name) in new[]
                 {
                     ("ordering.delivery", "Delivery ordering"),
                     ("ordering.takeaway", "Takeaway ordering"),
                     ("store.digital_menu", "Digital menu")
                 })
            Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
                new FeatureInput(key, name, null, EntitlementType.Boolean)))).IsSuccess);

        var searched = await _service.ListFeaturesAsync(1, 10, "ordering");
        Assert.Equal(2, searched.TotalCount);
        Assert.All(searched.Items, x => Assert.StartsWith("ordering.", x.Key));
        var byName = await _service.ListFeaturesAsync(1, 10, "DIGITAL");
        Assert.Equal("store.digital_menu", Assert.Single(byName.Items).Key);
        var page2 = await _service.ListFeaturesAsync(2, 2);
        Assert.Equal(3, page2.TotalCount);
        Assert.Single(page2.Items);
        var capped = await _service.ListFeaturesAsync(1, 500);
        Assert.Equal(100, capped.PageSize);

        Assert.True((await _service.CreatePlanAsync(PlanRequest("STARTER",
            Array.Empty<EntitlementInput>()))).IsSuccess);
        Assert.True((await _service.CreatePlanAsync(PlanRequest("GROWTH",
            Array.Empty<EntitlementInput>()))).IsSuccess);
        var plans = await _service.ListPlansAsync(true, 1, 10, "grow");
        Assert.Equal("GROWTH", Assert.Single(plans.Items).Code);
        var allPlans = await _service.ListPlansAsync(true, 1, 1);
        Assert.Equal(2, allPlans.TotalCount);
        Assert.Single(allPlans.Items);
    }

    private static CreatePlanRequest PlanRequest(string code, IReadOnlyList<EntitlementInput> entitlements)
        => new(code, $"Plan {code}", null, "Standard", PlanVisibility.Public, 1, false,
            1000m, 10000m, "PKR", 0, 3, entitlements);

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
