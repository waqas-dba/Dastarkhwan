using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// J-02 (H-06): store + main branch as one resumable onboarding step —
/// exactly once on retry, stranded store repaired, and no partial state
/// when the branch entitlement is missing (the step resumes after plan
/// selection). Same harness shape as StoreBranchServiceTests; on SQLite
/// the advisory locks are skipped, so these prove the sequential and
/// unique-index paths (PostgreSQL mode executes the locks).
/// </summary>
public sealed class EnsureStoreWithMainBranchTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private int _setupCount;

    public EnsureStoreWithMainBranchTests()
    {
        _connection.Open();
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private StoreService Service() => new(
        _db, _tenant, new TestHttpContextAccessor(_actor), _time,
        new FakeTenantIdLookup(_knownTenants),
        new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), new FakeStoreTenantStatusChecker());

    private Guid NewTenant(decimal? branchLimit = 1)
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        if (branchLimit is not null)
            _entitlements.ScriptNumeric("store.max_branches", branchLimit);
        return tenantId;
    }

    private EnsureStoreWithMainBranchRequest Request(string? name = null)
        => new(name ?? "Karachi Kitchen", $"karachi-kitchen-{++_setupCount}");

    [Fact]
    public async Task Fresh_tenant_gets_store_and_main_branch_exactly_once_on_retry()
    {
        var tenantId = NewTenant();
        var request = Request();
        var first = await Service().EnsureStoreWithMainBranchAsync(request);
        Assert.True(first.IsSuccess, first.Failure?.Message);
        Assert.True(first.Value!.StoreCreated);
        Assert.True(first.Value.BranchCreated);
        Assert.True(first.Value.MainBranch.IsMain);
        Assert.Equal(first.Value.Store.Id, first.Value.MainBranch.StoreId);

        // Resume/retry (even with different names) returns the same rows.
        var retry = await Service().EnsureStoreWithMainBranchAsync(
            new EnsureStoreWithMainBranchRequest("Renamed Later", null, "Other Branch"));
        Assert.True(retry.IsSuccess, retry.Failure?.Message);
        Assert.False(retry.Value!.StoreCreated);
        Assert.False(retry.Value.BranchCreated);
        Assert.Equal(first.Value.Store.Id, retry.Value.Store.Id);
        Assert.Equal(first.Value.MainBranch.Id, retry.Value.MainBranch.Id);

        Assert.Equal(1, await _db.Stores.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId));
        Assert.Equal(1, await _db.Branches.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId));
    }

    [Fact]
    public async Task Stranded_store_without_branch_gains_main_branch()
    {
        NewTenant();
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Karachi Kitchen", $"karachi-kitchen-{++_setupCount}"));
        Assert.True(store.IsSuccess, store.Failure?.Message);

        var ensured = await Service().EnsureStoreWithMainBranchAsync(Request());
        Assert.True(ensured.IsSuccess, ensured.Failure?.Message);
        Assert.False(ensured.Value!.StoreCreated);
        Assert.True(ensured.Value.BranchCreated);
        Assert.Equal(store.Value!.Id, ensured.Value.Store.Id);
        Assert.True(ensured.Value.MainBranch.IsMain);
    }

    [Fact]
    public async Task Without_branch_entitlement_nothing_is_created_and_step_resumes_after_plan()
    {
        var tenantId = NewTenant(branchLimit: null);
        var refused = await Service().EnsureStoreWithMainBranchAsync(Request());
        Assert.False(refused.IsSuccess);
        Assert.Equal("store.branches_not_entitled", refused.Failure!.Code);
        // No store-without-branch dead state left behind.
        Assert.Equal(0, await _db.Stores.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId));
        Assert.Equal(0, await _db.Branches.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId));

        _entitlements.ScriptNumeric("store.max_branches", 1);
        var resumed = await Service().EnsureStoreWithMainBranchAsync(Request());
        Assert.True(resumed.IsSuccess, resumed.Failure?.Message);
        Assert.True(resumed.Value!.StoreCreated);
        Assert.True(resumed.Value.BranchCreated);
    }

    [Fact]
    public async Task Live_branches_without_a_main_are_repaired_not_duplicated()
    {
        NewTenant(branchLimit: 3);
        var ensured = await Service().EnsureStoreWithMainBranchAsync(Request());
        Assert.True(ensured.IsSuccess, ensured.Failure?.Message);
        // Simulate the Main flag lost (main closed in an older flow).
        var branch = await _db.Branches.IgnoreQueryFilters()
            .SingleAsync(x => x.Id == ensured.Value!.MainBranch.Id);
        branch.IsMain = false;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var repaired = await Service().EnsureStoreWithMainBranchAsync(Request());
        Assert.True(repaired.IsSuccess, repaired.Failure?.Message);
        Assert.False(repaired.Value!.BranchCreated);
        Assert.Equal(ensured.Value.MainBranch.Id, repaired.Value.MainBranch.Id);
        Assert.True(repaired.Value.MainBranch.IsMain);
        Assert.Equal(1, await _db.Branches.IgnoreQueryFilters().CountAsync());
    }
}
