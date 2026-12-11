using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// Direct tests of the real <see cref="StoreResolver.GetTableNameAsync"/>
/// (public-ordering program, IBranchTableResolver): the table row is a
/// grandchild with no TenantId of its own, so tenant isolation rides
/// the branch join — the correct (tenant, branch, table) triple
/// answers the name, and a foreign tenant, a foreign branch of the
/// same tenant, or an unknown table all answer the identical null.
/// Orders' receipt tests use a fake for this seam; these pin the real
/// predicate. Same harness shape as StoreSectionTableServiceTests.
/// </summary>
public sealed class StoreTableNameResolverTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private TestHttpContextAccessor? _accessor;
    private int _setupCount;

    public StoreTableNameResolverTests()
    {
        _connection.Open();
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private IHttpContextAccessor Accessor() => _accessor ??= new TestHttpContextAccessor(_actor);

    private StoreService Service() => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus);

    /// <summary>Registers a tenant with a store and two branches; the
    /// ambient tenant is left on the new tenant.</summary>
    private async Task<(Guid TenantId, StoreBranchDto Branch, StoreBranchDto OtherBranch)> SetupTenantAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Karachi Kitchen", $"karachi-kitchen-table-name-{++_setupCount}"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        var other = await Service().CreateBranchAsync(new CreateBranchRequest("Second Branch"));
        Assert.True(other.IsSuccess, other.Failure?.Message);
        return (tenantId, branch.Value!, other.Value!);
    }

    private async Task<BranchTableDto> CreateTableAsync(Guid branchId, string name)
    {
        var table = await Service().CreateTableAsync(branchId, new CreateBranchTableRequest(name));
        Assert.True(table.IsSuccess, table.Failure?.Message);
        return table.Value!;
    }

    [Fact]
    public async Task Correct_tenant_and_branch_returns_the_table_name()
    {
        var (tenantId, branch, _) = await SetupTenantAsync();
        var table = await CreateTableAsync(branch.Id, "5");
        var (otherTenantId, otherBranch, _) = await SetupTenantAsync();
        var otherTable = await CreateTableAsync(otherBranch.Id, "9");

        var resolver = new StoreResolver(_db);
        Assert.Equal("5", await resolver.GetTableNameAsync(tenantId, branch.Id, table.Id));
        Assert.Equal("9", await resolver.GetTableNameAsync(otherTenantId, otherBranch.Id, otherTable.Id));
    }

    [Fact]
    public async Task Foreign_tenant_answers_null()
    {
        var (tenantId, branch, _) = await SetupTenantAsync();
        var table = await CreateTableAsync(branch.Id, "5");
        var (otherTenantId, _, _) = await SetupTenantAsync();

        var resolver = new StoreResolver(_db);
        // The real branch+table ids under the wrong tenant: null,
        // indistinguishable from a missing table.
        Assert.Null(await resolver.GetTableNameAsync(otherTenantId, branch.Id, table.Id));
        Assert.Equal("5", await resolver.GetTableNameAsync(tenantId, branch.Id, table.Id));
    }

    [Fact]
    public async Task Foreign_branch_of_the_same_tenant_answers_null()
    {
        var (tenantId, branch, otherBranch) = await SetupTenantAsync();
        var table = await CreateTableAsync(branch.Id, "5");

        var resolver = new StoreResolver(_db);
        Assert.Null(await resolver.GetTableNameAsync(tenantId, otherBranch.Id, table.Id));
        Assert.Equal("5", await resolver.GetTableNameAsync(tenantId, branch.Id, table.Id));
    }

    [Fact]
    public async Task Unknown_table_answers_null()
    {
        var (tenantId, branch, _) = await SetupTenantAsync();
        await CreateTableAsync(branch.Id, "5");

        var resolver = new StoreResolver(_db);
        Assert.Null(await resolver.GetTableNameAsync(tenantId, branch.Id, Guid.NewGuid()));
    }
}
