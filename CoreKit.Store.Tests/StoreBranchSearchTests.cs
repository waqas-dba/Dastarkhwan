using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// B-25(b) (D-128): the branches list search — the products/orders pattern
/// (a contains over name and code) added to the paged branch list. Same
/// harness shape as StoreBranchServiceTests.
/// </summary>
public sealed class StoreBranchSearchTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private TestHttpContextAccessor? _accessor;

    public StoreBranchSearchTests()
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

    private async Task SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric("store.max_branches", 5);
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Search Kitchen", $"search-kitchen-{Guid.NewGuid():N}"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        foreach (var name in new[] { "Clifton", "DHA Phase 6", "Clifton Annex" })
        {
            var branch = await Service().CreateBranchAsync(new CreateBranchRequest(name));
            Assert.True(branch.IsSuccess, branch.Failure?.Message);
        }
    }

    [Fact]
    public async Task The_branches_list_searches_by_name_and_code()
    {
        await SetupAsync();
        var service = Service();

        var all = await service.ListBranchesAsync(1, 20);
        Assert.True(all.IsSuccess, all.Failure?.Message);
        Assert.Equal(3, all.Value!.TotalCount);

        var byName = await service.ListBranchesAsync(1, 20, "Clifton");
        Assert.Equal(2, byName.Value!.TotalCount);
        Assert.All(byName.Value.Items, b => Assert.Contains("Clifton", b.Name));

        // Codes are derived from names (D-049): a code search finds the branch.
        var byCode = await service.ListBranchesAsync(1, 20, "dha-phase-6");
        var hit = Assert.Single(byCode.Value!.Items);
        Assert.Equal("DHA Phase 6", hit.Name);

        var none = await service.ListBranchesAsync(1, 20, "no-such-branch");
        Assert.Equal(0, none.Value!.TotalCount);
        Assert.Empty(none.Value.Items);
    }
}
