using CoreKit.Delivery.Contracts;
using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using CoreKit.Store.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>Store/building boundary: one per store, circle or polygon,
/// Store-owned, permission-true, invalid shapes refused, remove works.</summary>
public sealed class StoreBoundaryTests : IDisposable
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

    public StoreBoundaryTests()
    {
        _connection.Open();
        _db = new StoreDbContext(_testDb.Builder<StoreDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private StoreService Service(IStorePermissionChecker? checker = null,
        IConfiguration? configuration = null) => new(
        _db, _tenant, _accessor ??= new TestHttpContextAccessor(_actor), _time,
        new FakeTenantIdLookup(_knownTenants),
        checker ?? new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(new FakeSubscriptionEntitlementReader()), _tenantStatus,
        configuration: configuration);

    private async Task SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Boundary Kitchen", $"boundary-kitchen-{++_setupCount}"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
    }

    private static readonly GeoPointDto[] Square =
    {
        new(31.50m, 74.34m), new(31.50m, 74.38m), new(31.54m, 74.38m), new(31.54m, 74.34m)
    };

    [Fact]
    public async Task Circle_then_polygon_replaces_the_one_boundary()
    {
        await SetupAsync();
        Assert.Null((await Service().GetStoreBoundaryAsync()).Value);

        var circle = await Service().SaveStoreBoundaryAsync(new SaveStoreBoundaryRequest(
            StoreBoundaryShapeTypes.Circle, 31.5204m, 74.3587m, 0.25m));
        Assert.True(circle.IsSuccess, circle.Failure?.Message);
        Assert.Equal(0.25m, circle.Value!.RadiusKm);

        var polygon = await Service().SaveStoreBoundaryAsync(new SaveStoreBoundaryRequest(
            StoreBoundaryShapeTypes.Polygon, Polygon: Square));
        Assert.True(polygon.IsSuccess, polygon.Failure?.Message);
        Assert.Null(polygon.Value!.RadiusKm);
        Assert.Equal(Square, polygon.Value.Polygon!);

        var read = await Service().GetStoreBoundaryAsync();
        Assert.Equal(StoreBoundaryShapeTypes.Polygon, read.Value!.ShapeType);
        Assert.Equal(1, await _db.Boundaries.CountAsync());
    }

    [Fact]
    public async Task Invalid_boundaries_are_refused()
    {
        await SetupAsync();
        // Circle without centre / radius too big / polygon bowtie / mixed shape.
        Assert.False((await Service().SaveStoreBoundaryAsync(new SaveStoreBoundaryRequest(
            StoreBoundaryShapeTypes.Circle, null, null, 1m))).IsSuccess);
        Assert.False((await Service().SaveStoreBoundaryAsync(new SaveStoreBoundaryRequest(
            StoreBoundaryShapeTypes.Circle, 31.5m, 74.3m, 500m))).IsSuccess);
        Assert.False((await Service().SaveStoreBoundaryAsync(new SaveStoreBoundaryRequest(
            StoreBoundaryShapeTypes.Polygon, Polygon: new[]
            {
                new GeoPointDto(31.50m, 74.34m), new GeoPointDto(31.54m, 74.38m),
                new GeoPointDto(31.50m, 74.38m), new GeoPointDto(31.54m, 74.34m)
            }))).IsSuccess);
        Assert.False((await Service().SaveStoreBoundaryAsync(new SaveStoreBoundaryRequest(
            StoreBoundaryShapeTypes.Circle, 31.5m, 74.3m, 1m, Square))).IsSuccess);
        Assert.Null((await Service().GetStoreBoundaryAsync()).Value);
    }

    [Fact]
    public async Task Boundary_polygon_cap_reads_delivery_max_zone_polygon_points()
    {
        await SetupAsync();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Delivery:MaxZonePolygonPoints"] = "3"
            })
            .Build();
        var tight = Service(configuration: configuration);
        // 4 corners over the configured cap of 3: refused.
        var over = await tight.SaveStoreBoundaryAsync(new SaveStoreBoundaryRequest(
            StoreBoundaryShapeTypes.Polygon, Polygon: Square));
        Assert.False(over.IsSuccess);
        Assert.Contains("3 corners", over.Failure!.Message);
        // A triangle at the cap saves; the default (100) service also
        // still accepts the square.
        Assert.True((await tight.SaveStoreBoundaryAsync(new SaveStoreBoundaryRequest(
            StoreBoundaryShapeTypes.Polygon, Polygon: Square.Take(3).ToArray()))).IsSuccess);
        Assert.True((await Service().SaveStoreBoundaryAsync(new SaveStoreBoundaryRequest(
            StoreBoundaryShapeTypes.Polygon, Polygon: Square))).IsSuccess);
    }

    [Fact]
    public async Task Remove_is_idempotent_and_writes_need_store_manage()
    {
        await SetupAsync();
        Assert.True((await Service().SaveStoreBoundaryAsync(new SaveStoreBoundaryRequest(
            StoreBoundaryShapeTypes.Circle, 31.5204m, 74.3587m, 0.25m))).IsSuccess);

        var viewer = new FakeStorePermissionChecker(false, StorePermissionNames.View);
        Assert.True((await Service(viewer).GetStoreBoundaryAsync()).IsSuccess);
        var denied = await Service(viewer).SaveStoreBoundaryAsync(new SaveStoreBoundaryRequest(
            StoreBoundaryShapeTypes.Circle, 31.5m, 74.3m, 1m));
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.Failure!.HttpStatus);
        Assert.False((await Service(viewer).DeleteStoreBoundaryAsync()).IsSuccess);

        Assert.True((await Service().DeleteStoreBoundaryAsync()).Value);
        Assert.Null((await Service().GetStoreBoundaryAsync()).Value);
        Assert.True((await Service().DeleteStoreBoundaryAsync()).Value);
    }
}