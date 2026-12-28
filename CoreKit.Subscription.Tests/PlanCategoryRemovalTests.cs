using System.Text.Json;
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
/// Owner ruling 2026-12-13: plan category is removed end-to-end (request and
/// response contracts, validation, domain, persistence column via migration,
/// search). These tests pin the post-removal contract: create / draft-update /
/// publish / platform list / public list all work with no category anywhere,
/// search matches code/name only, serialized shapes carry no category member,
/// and a legacy client still sending "category" in JSON is ignored rather
/// than rejected (ASP.NET Core / System.Text.Json default unknown-member
/// handling; no strict rejection is configured in the host).
/// </summary>
public sealed class PlanCategoryRemovalTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;

    public PlanCategoryRemovalTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Fact]
    public async Task Plan_create_update_publish_and_lists_work_without_category()
    {
        Assert.True((await _service.CreateFeatureAsync(new CreateFeatureRequest(
            new FeatureInput("store.digital_menu", "Digital menu", null, EntitlementType.Boolean)))).IsSuccess);

        await PlanFixture.EnsureRegistryFeaturesAsync(_service);
        var created = await _service.CreatePlanAsync(new CreatePlanRequest(
            "GROWTH", "Growth Plan", "For growing shops", PlanVisibility.Public,
            1, true, 1000m, 10000m, "PKR", 0, 3,
            PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true) })));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        // T7: the supplied code is ignored; the code is generated from the name.
        Assert.Equal("GROWTH-PLAN", created.Value!.Code);
        Assert.Equal("Growth Plan", created.Value.Name);

        var updated = await _service.UpdateDraftAsync(created.Value.Id, new UpdateDraftPlanRequest(
            "Growth Plan Plus", null, PlanVisibility.Public,
            1, true, 1200m, 12000m, "PKR", 0, 3,
            PlanFixture.Complete(new[] { new EntitlementInput("store.digital_menu", true) })));
        Assert.True(updated.IsSuccess, updated.Failure?.Message);
        Assert.Equal("Growth Plan Plus", updated.Value!.Name);
        Assert.Equal(1200m, updated.Value.DraftVersion!.MonthlyPrice);

        var published = await _service.PublishAsync(created.Value.Id,
            new PublishPlanRequest(_time.Now.UtcDateTime));
        Assert.True(published.IsSuccess, published.Failure?.Message);

        // Platform list (detail-equivalent projection) and the anonymous
        // public list both answer the same category-free shape.
        var platform = Assert.Single((await _service.ListPlansAsync(true, 1, 10)).Items);
        Assert.Equal(created.Value.Id, platform.Id);
        var publicPlan = Assert.Single((await _service.ListPlansAsync(false, 1, 10)).Items);
        Assert.Equal(created.Value.Id, publicPlan.Id);
        Assert.Equal(1200m, publicPlan.MonthlyPrice);

        // Search matches code/name only — a former category word finds nothing.
        Assert.Single((await _service.ListPlansAsync(true, 1, 10, "growth")).Items);
        Assert.Empty((await _service.ListPlansAsync(true, 1, 10, "standard")).Items);
    }

    [Fact]
    public void Plan_contracts_carry_no_category_member_and_legacy_json_category_is_ignored()
    {
        Assert.DoesNotContain(typeof(CreatePlanRequest).GetProperties(),
            p => p.Name.Equals("Category", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(UpdateDraftPlanRequest).GetProperties(),
            p => p.Name.Equals("Category", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(PlanDto).GetProperties(),
            p => p.Name.Equals("Category", StringComparison.OrdinalIgnoreCase));

        // Transitional posture: an old frontend still sending "category" must
        // not be rejected — unknown JSON members are ignored by default.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var legacy = JsonSerializer.Deserialize<CreatePlanRequest>(
            """{"code":"LEGACY","name":"Legacy","description":null,"category":"Standard","visibility":0,"displayOrder":1,"recommended":false,"monthlyPrice":1000,"annualPrice":10000,"currency":"PKR","trialDays":0,"gracePeriodDays":3,"entitlements":[]}""",
            options);
        Assert.NotNull(legacy);
        Assert.Equal("LEGACY", legacy!.Code);

        var serialized = JsonSerializer.Serialize(legacy, options);
        Assert.DoesNotContain("category", serialized, StringComparison.OrdinalIgnoreCase);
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
