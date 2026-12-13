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
/// T7 (owner 2026-12-13): the plan code is auto-generated server-side from
/// the plan name — upper-case kebab slug (the style of existing stored
/// codes), at most 80 characters, collisions suffixed -2, -3, … with no
/// duplicate error for the operator, immutable after creation (renaming a
/// draft never changes it), and existing plans keep their codes. A Code
/// value sent by an older client is ignored.
/// </summary>
public sealed class PlanCodeGenerationTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly SubscriptionDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero) };
    private readonly SubscriptionService _service;

    public PlanCodeGenerationTests()
    {
        _connection.Open();
        _db = new SubscriptionDbContext(_testDb.Builder<SubscriptionDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
        _service = new SubscriptionService(_db, _tenant, new TestHttpContextAccessor(Guid.NewGuid()), _time,
            permissions: new FakeSubscriptionPermissionChecker(allowAll: true));
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    [Theory]
    [InlineData("Growth", "GROWTH")]
    [InlineData("  Growth Plan  ", "GROWTH-PLAN")]
    [InlineData("Growth   Plan", "GROWTH-PLAN")]
    [InlineData("Pro (Annual)!", "PRO-ANNUAL")]
    [InlineData("Plan 2.0", "PLAN-2-0")]
    [InlineData("--Starter--", "STARTER")]
    [InlineData("Café Deluxe", "CAFE-DELUXE")]
    [InlineData("naïve café", "NAIVE-CAFE")]
    [InlineData("123 Go", "123-GO")]
    [InlineData("!!!", "PLAN")]
    [InlineData("پلان", "PLAN")]
    public async Task Code_is_the_upper_kebab_slug_of_the_name(string name, string expectedCode)
    {
        var created = await _service.CreatePlanAsync(PlanRequest(name));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        Assert.Equal(expectedCode, created.Value!.Code);
    }

    [Fact]
    public async Task Long_name_code_is_capped_at_80_characters_without_a_trailing_dash()
    {
        var created = await _service.CreatePlanAsync(PlanRequest(new string('A', 160)));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        Assert.Equal(80, created.Value!.Code.Length);

        // The 80th slug character would be a dash: it is trimmed, not kept.
        var dashed = await _service.CreatePlanAsync(
            PlanRequest(new string('B', 79) + " " + new string('C', 40)));
        Assert.True(dashed.IsSuccess, dashed.Failure?.Message);
        Assert.Equal(new string('B', 79), dashed.Value!.Code);
    }

    [Fact]
    public async Task Same_name_plans_get_collision_suffixes_not_a_duplicate_error()
    {
        var first = await _service.CreatePlanAsync(PlanRequest("Growth"));
        var second = await _service.CreatePlanAsync(PlanRequest("Growth"));
        var third = await _service.CreatePlanAsync(PlanRequest("growth!"));
        Assert.True(first.IsSuccess && second.IsSuccess && third.IsSuccess);
        Assert.Equal("GROWTH", first.Value!.Code);
        Assert.Equal("GROWTH-2", second.Value!.Code);
        Assert.Equal("GROWTH-3", third.Value!.Code);
    }

    [Fact]
    public async Task Empty_slug_fallback_also_suffixes_on_collision()
    {
        var first = await _service.CreatePlanAsync(PlanRequest("!!!"));
        var second = await _service.CreatePlanAsync(PlanRequest("???"));
        Assert.Equal("PLAN", first.Value!.Code);
        Assert.Equal("PLAN-2", second.Value!.Code);
    }

    [Fact]
    public async Task Collision_suffix_still_fits_the_80_character_column()
    {
        var name = new string('A', 160);
        var first = await _service.CreatePlanAsync(PlanRequest(name));
        var second = await _service.CreatePlanAsync(PlanRequest(name));
        Assert.True(first.IsSuccess && second.IsSuccess);
        Assert.Equal(80, first.Value!.Code.Length);
        Assert.Equal(new string('A', 78) + "-2", second.Value!.Code);
    }

    [Fact]
    public async Task Supplied_code_is_ignored_and_missing_code_is_fine()
    {
        // An older client still sending a code: it never wins over the
        // generated slug, even when it is not a slug at all.
        var supplied = await _service.CreatePlanAsync(PlanRequest("Growth") with { Code = "custom code!" });
        Assert.True(supplied.IsSuccess, supplied.Failure?.Message);
        Assert.Equal("GROWTH", supplied.Value!.Code);

        var missing = await _service.CreatePlanAsync(PlanRequest("Starter") with { Code = null });
        Assert.True(missing.IsSuccess, missing.Failure?.Message);
        Assert.Equal("STARTER", missing.Value!.Code);
    }

    [Fact]
    public async Task Renaming_a_draft_never_changes_the_code()
    {
        var created = await _service.CreatePlanAsync(PlanRequest("Growth"));
        Assert.True(created.IsSuccess);
        var renamed = await _service.UpdateDraftAsync(created.Value!.Id, new UpdateDraftPlanRequest(
            "Completely Different", null, PlanVisibility.Public, 1, false,
            1000m, 10000m, "PKR", 0, 3, Array.Empty<EntitlementInput>()));
        Assert.True(renamed.IsSuccess, renamed.Failure?.Message);
        Assert.Equal("Completely Different", renamed.Value!.Name);
        Assert.Equal("GROWTH", renamed.Value.Code);
    }

    [Fact]
    public async Task Existing_plan_keeps_its_code_and_blocks_the_generated_twin()
    {
        // A pre-T7 plan with a hand-chosen code keeps it untouched, and a
        // new plan whose name slugs to that code takes the suffix instead
        // of colliding or overwriting.
        _db.Plans.Add(new SubscriptionPlan
        {
            Id = Guid.NewGuid(), Code = "GROWTH", Name = "Legacy Growth",
            Visibility = PlanVisibility.Public, Status = PlanStatus.Published,
            CreatedAtUtc = _time.Now.UtcDateTime
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var created = await _service.CreatePlanAsync(PlanRequest("Growth"));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        Assert.Equal("GROWTH-2", created.Value!.Code);
        var legacy = await _db.Plans.AsNoTracking().SingleAsync(x => x.Name == "Legacy Growth");
        Assert.Equal("GROWTH", legacy.Code);
    }

    private static CreatePlanRequest PlanRequest(string name)
        => new(null, name, null, PlanVisibility.Public, 1, false,
            1000m, 10000m, "PKR", 0, 3, Array.Empty<EntitlementInput>());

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
