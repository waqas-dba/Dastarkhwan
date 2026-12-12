using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// D-030-pattern coverage for Store (D-048): the tenant query filters isolate tenants at
/// the DbContext level and fail closed with no resolved tenant; the service-layer guard
/// denies an actor who lacks the operation's permission (or when no checker is wired),
/// while system composition without an actor proceeds; and the cross-module resolver
/// answers by explicit tenant id with no ambient tenant at all.
/// </summary>
public sealed class StoreIsolationAndGuardTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();

    public StoreIsolationAndGuardTests()
    {
        _connection.Open();
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private StoreService Service(IStorePermissionChecker? checker, bool withActor = true)
    {
        // The harness fake carries the actor as instance state (the D-097 standard):
        // withActor: false yields a genuinely actorless service — null context by
        // construction. This helper previously built a fresh real HttpContextAccessor
        // per call and never cleared it on the actorless branch, so the "actorless"
        // service read whatever context an earlier call on the same async flow had
        // left in the real accessor's shared static AsyncLocal — the fail-closed
        // guard pin below could silently run WITH an actor, nondeterministically
        // (REL-01; the D-092 trap class). Instance state removes the shared slot.
        var accessor = withActor ? new TestHttpContextAccessor(_actor) : new TestHttpContextAccessor();
        return new StoreService(_db, _tenant, accessor, _time, new FakeTenantIdLookup(_knownTenants), checker,
            null, new FakeStoreTenantStatusChecker());
    }

    private static FakeStorePermissionChecker AllowAll => new(allowAll: true);
    private static FakeStorePermissionChecker DenyAll => new();

    private async Task<StoreDto> CreateStoreAsync(Guid tenantId, string slug)
    {
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        var result = await Service(AllowAll).CreateStoreAsync(new CreateStoreRequest($"Store {slug}", slug));
        Assert.True(result.IsSuccess);
        return result.Value!;
    }

    [Fact]
    public async Task Tenant_query_filter_hides_other_tenants_stores_and_fails_closed_without_a_tenant()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        await CreateStoreAsync(tenantA, "store-a");
        await CreateStoreAsync(tenantB, "store-b");

        _tenant.Id = tenantA;
        var visibleToA = await _db.Stores.Select(x => x.Slug).ToListAsync();
        Assert.Equal(new[] { "store-a" }, visibleToA);

        _tenant.Id = tenantB;
        var visibleToB = await _db.Stores.Select(x => x.Slug).ToListAsync();
        Assert.Equal(new[] { "store-b" }, visibleToB);

        // No resolved tenant: the filtered sets return nothing — fail closed, never all rows.
        _tenant.Id = null;
        Assert.Empty(await _db.Stores.ToListAsync());
        Assert.Empty(await _db.AuditLogs.ToListAsync());
    }

    [Fact]
    public async Task Get_store_by_id_from_another_tenant_is_not_found()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var storeA = await CreateStoreAsync(tenantA, "store-a");
        await CreateStoreAsync(tenantB, "store-b");

        _tenant.Id = tenantB;
        var result = await Service(AllowAll).GetStoreAsync(storeA.Id);

        // Indistinguishable from a store that does not exist at all.
        Assert.False(result.IsSuccess);
        Assert.Equal("store.not_found", result.Failure!.Code);
        Assert.Equal(404, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Guard_denies_writes_without_the_manage_permission()
    {
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId, "store-a");
        _tenant.Id = tenantId;
        var viewOnly = Service(new FakeStorePermissionChecker(false, StorePermissionNames.View));

        var update = await viewOnly.UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Renamed", null, null, null, null, null, null, "PKR", "en-PK", true));
        Assert.False(update.IsSuccess);
        Assert.Equal("store.forbidden", update.Failure!.Code);
        Assert.Equal(403, update.Failure.HttpStatus);

        var activate = await viewOnly.ActivateAsync(new ChangeStoreStatusRequest());
        Assert.False(activate.IsSuccess);
        Assert.Equal("store.forbidden", activate.Failure!.Code);

        // The read the checker DOES allow still works.
        var read = await viewOnly.GetCurrentStoreAsync();
        Assert.True(read.IsSuccess);
    }

    [Fact]
    public async Task Guard_denies_a_second_create_without_the_manage_permission()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;

        var result = await Service(DenyAll).CreateStoreAsync(new CreateStoreRequest("Nope", "nope"));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.forbidden", result.Failure!.Code);
        Assert.Empty(await _db.Stores.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task Guard_denies_reads_without_the_view_permission_and_forbids_the_audit_list()
    {
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId, "store-a");
        _tenant.Id = tenantId;
        var denied = Service(DenyAll);

        var read = await denied.GetCurrentStoreAsync();
        Assert.False(read.IsSuccess);
        Assert.Equal("store.forbidden", read.Failure!.Code);

        // Audit C-A04: the audit list answers an honest 403, not empty-200.
        var page = await denied.ListAuditAsync(1, 10);
        Assert.False(page.IsSuccess);
        Assert.Equal("store.forbidden", page.Failure!.Code);
        Assert.Equal(403, page.Failure.HttpStatus);
    }

    [Fact]
    public async Task Write_paths_use_the_fresh_permission_check_not_the_standard_one()
    {
        // ST-02 fake upgrade (spec §B.3): the checker grants Manage on the STANDARD
        // check but not on the FRESH one. If the write path consulted the standard
        // (cache-backed) answer it would proceed; the D-030 rule says writes re-check
        // fresh, so the update must be denied — and the recording proves which check ran.
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId, "store-a");
        _tenant.Id = tenantId;
        var checker = new FakeStorePermissionChecker(false, StorePermissionNames.View, StorePermissionNames.Manage);
        checker.FreshAllowed.Remove(StorePermissionNames.Manage);

        var update = await Service(checker).UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Renamed", null, null, null, null, null, null, "PKR", "en-PK", true));

        Assert.False(update.IsSuccess);
        Assert.Equal("store.forbidden", update.Failure!.Code);
        Assert.Contains(StorePermissionNames.Manage, checker.FreshChecks);
        Assert.DoesNotContain(StorePermissionNames.Manage, checker.StandardChecks);
    }

    [Fact]
    public async Task Write_proceeds_on_a_fresh_allowance_the_standard_check_denies()
    {
        // The mirror image: the standard check denies Manage (a stale cached answer
        // would block the write), the fresh check grants it — the write must succeed,
        // which is only possible if the service asked the fresh question.
        var tenantId = Guid.NewGuid();
        await CreateStoreAsync(tenantId, "store-a");
        _tenant.Id = tenantId;
        var checker = new FakeStorePermissionChecker(false, StorePermissionNames.View);
        checker.FreshAllowed.Add(StorePermissionNames.Manage);

        var update = await Service(checker).UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Renamed", null, null, null, null, null, null, "PKR", "en-PK", true));

        Assert.True(update.IsSuccess);
        Assert.Equal("Renamed", update.Value!.Name);
        Assert.Contains(StorePermissionNames.Manage, checker.FreshChecks);
        Assert.DoesNotContain(StorePermissionNames.Manage, checker.StandardChecks);
    }

    [Fact]
    public async Task Guard_fails_closed_for_an_actor_when_no_checker_is_wired()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;

        var result = await Service(null).CreateStoreAsync(new CreateStoreRequest("Nope", "nope"));

        Assert.False(result.IsSuccess);
        Assert.Equal("store.forbidden", result.Failure!.Code);
    }

    [Fact]
    public async Task Missing_actor_outside_system_call_fails_closed_and_explicit_system_call_succeeds()
    {
        // B-02 hardening: missing identity alone must fail closed; only an explicit
        // StoreSystemCall.Begin() scope allows trusted server composition without an actor.
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;

        var denied = await Service(null, withActor: false).CreateStoreAsync(new CreateStoreRequest("No Actor", "no-actor"));
        Assert.False(denied.IsSuccess);
        Assert.Equal("store.forbidden", denied.Failure!.Code);

        using (StoreSystemCall.Begin())
        {
            var result = await Service(null, withActor: false).CreateStoreAsync(new CreateStoreRequest("System Made", "system-made"));
            Assert.True(result.IsSuccess);
            Assert.Equal(StoreStatus.Draft, result.Value!.Status);
        }
    }

    [Fact]
    public async Task Resolver_answers_by_tenant_without_a_resolved_tenant()
    {
        var tenantId = Guid.NewGuid();
        var store = await CreateStoreAsync(tenantId, "store-a");

        _tenant.Id = null; // the resolver must not depend on ambient tenant state
        var resolver = new StoreResolver(_db);

        var summary = await resolver.GetStoreByTenantAsync(tenantId);
        Assert.NotNull(summary);
        Assert.Equal(store.Id, summary!.StoreId);
        Assert.Equal("store-a", summary.Slug);
        Assert.Equal(StoreStatus.Draft, summary.Status);
        Assert.Equal(StoreStatus.Draft, await resolver.GetStoreStatusAsync(tenantId));

        Assert.Null(await resolver.GetStoreByTenantAsync(Guid.NewGuid()));
        Assert.Null(await resolver.GetStoreStatusAsync(Guid.NewGuid()));
    }
}
