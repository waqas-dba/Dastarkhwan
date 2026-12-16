using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using CoreKit.Store.Tests.Support;
using CoreKit.Store.Validation;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>Store primary location (map editor): the main store's ONE
/// pin on the store row — save/read/replace/clear, marker validation,
/// tenant isolation, store.manage-only writes, audit + stamp.</summary>
public sealed class StoreLocationTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private IHttpContextAccessor? _accessor;
    private int _setupCount;

    public StoreLocationTests()
    {
        _connection.Open();
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private StoreService Service(IStorePermissionChecker? checker = null) => new(
        _db, _tenant, _accessor ??= new TestHttpContextAccessor(_actor), _time,
        new FakeTenantIdLookup(_knownTenants),
        checker ?? new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(new FakeSubscriptionEntitlementReader()), _tenantStatus);

    private async Task<Guid> SetupTenantAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Location Kitchen", $"location-kitchen-{++_setupCount}"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        Assert.Null(store.Value!.Latitude);
        Assert.Null(store.Value.Longitude);
        return tenantId;
    }

    [Fact]
    public async Task Save_read_replace_and_clear_the_one_store_pin()
    {
        await SetupTenantAsync();

        var saved = await Service().UpdateStoreLocationAsync(
            new UpdateStoreLocationRequest(31.5204m, 74.3587m));
        Assert.True(saved.IsSuccess, saved.Failure?.Message);
        Assert.Equal(31.5204m, saved.Value!.Latitude);
        Assert.Equal(74.3587m, saved.Value.Longitude);

        // Read back through the profile/get surface (StoreDto).
        var read = await Service().GetCurrentStoreAsync();
        Assert.Equal(31.5204m, read.Value!.Latitude);
        Assert.Equal(74.3587m, read.Value.Longitude);
        var byId = await Service().GetStoreAsync(read.Value.Id);
        Assert.Equal(31.5204m, byId.Value!.Latitude);

        // Replace: still exactly one store row, new pin, stamp rotated.
        var stampBefore = await _db.Stores.AsNoTracking()
            .Select(x => x.ConcurrencyStamp).SingleAsync();
        var replaced = await Service().UpdateStoreLocationAsync(
            new UpdateStoreLocationRequest(24.8608m, 67.0011m));
        Assert.True(replaced.IsSuccess, replaced.Failure?.Message);
        Assert.Equal(24.8608m, replaced.Value!.Latitude);
        Assert.Equal(1, await _db.Stores.IgnoreQueryFilters().CountAsync());
        var stampAfter = await _db.Stores.AsNoTracking()
            .Select(x => x.ConcurrencyStamp).SingleAsync();
        Assert.NotEqual(stampBefore, stampAfter);

        // Clear: both null (branch-marker semantics).
        var cleared = await Service().UpdateStoreLocationAsync(
            new UpdateStoreLocationRequest(null, null));
        Assert.True(cleared.IsSuccess, cleared.Failure?.Message);
        Assert.Null(cleared.Value!.Latitude);
        Assert.Null((await Service().GetCurrentStoreAsync()).Value!.Longitude);

        // One audit row per mutation.
        var audits = await _db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Operation == "store.location_updated").CountAsync();
        Assert.Equal(3, audits);
    }

    [Fact]
    public async Task Invalid_locations_are_refused_and_nothing_is_saved()
    {
        await SetupTenantAsync();
        foreach (var bad in new[]
        {
            new UpdateStoreLocationRequest(31.5204m, null),   // unpaired
            new UpdateStoreLocationRequest(null, 74.3587m),   // unpaired
            new UpdateStoreLocationRequest(91m, 74.3587m),    // latitude range
            new UpdateStoreLocationRequest(-90.01m, 74.3587m),
            new UpdateStoreLocationRequest(31.5204m, 181m),   // longitude range
            new UpdateStoreLocationRequest(31.5204m, -180.01m),
            new UpdateStoreLocationRequest(0m, 0m),           // placeholder
        })
        {
            var denied = await Service().UpdateStoreLocationAsync(bad);
            Assert.False(denied.IsSuccess);
            Assert.Equal("store.validation", denied.Failure!.Code);
        }
        var read = await Service().GetCurrentStoreAsync();
        Assert.Null(read.Value!.Latitude);
        Assert.Null(read.Value.Longitude);

        // Range edges are valid.
        var edge = await Service().UpdateStoreLocationAsync(
            new UpdateStoreLocationRequest(-90m, 180m));
        Assert.True(edge.IsSuccess, edge.Failure?.Message);
    }

    [Fact]
    public async Task Location_is_tenant_scoped()
    {
        var tenantA = await SetupTenantAsync();
        Assert.True((await Service().UpdateStoreLocationAsync(
            new UpdateStoreLocationRequest(31.5204m, 74.3587m))).IsSuccess);

        // Tenant B has its own store with no pin; writing B's pin
        // never touches A's.
        await SetupTenantAsync();
        Assert.Null((await Service().GetCurrentStoreAsync()).Value!.Latitude);
        Assert.True((await Service().UpdateStoreLocationAsync(
            new UpdateStoreLocationRequest(24.8608m, 67.0011m))).IsSuccess);

        _tenant.Id = tenantA;
        var readA = await Service().GetCurrentStoreAsync();
        Assert.Equal(31.5204m, readA.Value!.Latitude);
        Assert.Equal(74.3587m, readA.Value.Longitude);
    }

    [Fact]
    public async Task Writes_need_store_manage()
    {
        await SetupTenantAsync();
        var viewer = new FakeStorePermissionChecker(false, StorePermissionNames.View);
        var denied = await Service(viewer).UpdateStoreLocationAsync(
            new UpdateStoreLocationRequest(31.5204m, 74.3587m));
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.Failure!.HttpStatus);
        Assert.Null((await Service().GetCurrentStoreAsync()).Value!.Latitude);
    }

    [Fact]
    public void Validator_mirrors_the_branch_marker_rules()
    {
        var validator = new UpdateStoreLocationRequestValidator();
        Assert.True(validator.Validate(new UpdateStoreLocationRequest(31.5m, 74.3m)).IsValid);
        Assert.True(validator.Validate(new UpdateStoreLocationRequest(null, null)).IsValid);
        Assert.False(validator.Validate(new UpdateStoreLocationRequest(31.5m, null)).IsValid);
        Assert.Equal(
            "The location marker cannot be (0, 0); supply the store's real coordinates or none.",
            validator.Validate(new UpdateStoreLocationRequest(0m, 0m)).Errors[0].ErrorMessage);
    }
}
