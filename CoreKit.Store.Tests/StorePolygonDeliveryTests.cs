using CoreKit.Store.Contracts;
using CoreKit.Store.Persistence;
using CoreKit.Store.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Store.Tests.Support;

namespace CoreKit.Store.Tests;

/// <summary>
/// Polygon delivery areas (completion program, A6): the pure
/// point-in-polygon verdict (inside / outside / on-edge / on-vertex,
/// ring treated as closed) and the delivery-settings operation's A6
/// rules — polygon validation, polygon mode requiring an effective
/// ring, the keep-the-stored-ring replace semantics, and radius mode
/// remaining byte-for-byte the D-118 behaviour. Same harness shape as
/// StoreDeliverySettingsTests (TestDb, D-062).
/// </summary>
public sealed class StorePolygonDeliveryTests : IDisposable
{
    // A square around a Lahore neighbourhood: lng 74.34–74.38,
    // lat 31.50–31.54. Centre ≈ (31.52, 74.36).
    private static readonly GeoPointDto[] Square =
    {
        new(31.50m, 74.34m), new(31.50m, 74.38m), new(31.54m, 74.38m), new(31.54m, 74.34m)
    };

    // ------------------------------------------------------------ GeoPolygon

    [Fact]
    public void A_point_inside_the_square_is_inside()
        => Assert.True(GeoPolygon.Contains(Square, 31.52m, 74.36m));

    [Fact]
    public void A_point_outside_the_square_is_outside()
    {
        Assert.False(GeoPolygon.Contains(Square, 31.60m, 74.36m)); // north
        Assert.False(GeoPolygon.Contains(Square, 31.52m, 74.30m)); // west
        Assert.False(GeoPolygon.Contains(Square, 24.86m, 67.00m)); // Karachi
    }

    [Fact]
    public void A_point_on_an_edge_or_a_vertex_counts_as_inside()
    {
        Assert.True(GeoPolygon.Contains(Square, 31.50m, 74.36m)); // on the south edge
        Assert.True(GeoPolygon.Contains(Square, 31.52m, 74.38m)); // on the east edge
        Assert.True(GeoPolygon.Contains(Square, 31.54m, 74.38m)); // a vertex
    }

    [Fact]
    public void The_ring_is_treated_as_closed_without_a_repeated_first_point()
    {
        // The west edge exists only via the closing segment (last → first).
        Assert.True(GeoPolygon.Contains(Square, 31.52m, 74.34m));
        Assert.False(GeoPolygon.Contains(Square, 31.52m, 74.339m));
    }

    [Fact]
    public void A_ring_with_fewer_than_three_points_contains_nothing()
    {
        Assert.False(GeoPolygon.Contains(null, 31.52m, 74.36m));
        Assert.False(GeoPolygon.Contains(Array.Empty<GeoPointDto>(), 31.52m, 74.36m));
        Assert.False(GeoPolygon.Contains(new[] { new GeoPointDto(31.5m, 74.3m), new GeoPointDto(31.5m, 74.4m) },
            31.5m, 74.35m));
    }

    [Fact]
    public void A_concave_ring_excludes_its_notch()
    {
        // An L: the full square minus its north-east quadrant.
        var ell = new GeoPointDto[]
        {
            new(31.50m, 74.34m), new(31.50m, 74.38m), new(31.52m, 74.38m),
            new(31.52m, 74.36m), new(31.54m, 74.36m), new(31.54m, 74.34m)
        };
        Assert.True(GeoPolygon.Contains(ell, 31.51m, 74.37m));  // south-east arm
        Assert.True(GeoPolygon.Contains(ell, 31.53m, 74.35m));  // north-west arm
        Assert.False(GeoPolygon.Contains(ell, 31.53m, 74.37m)); // the notch
    }

    // ------------------------------------------------------ settings operation

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private int _setupCount;

    public StorePolygonDeliveryTests()
    {
        _connection.Open();
        _options = _testDb.Builder<StoreDbContext>(_connection).Options;
        _db = new StoreDbContext(_options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private TestHttpContextAccessor? _accessor;
    private IHttpContextAccessor Accessor() => _accessor ??= new TestHttpContextAccessor(_actor);

    private StoreService Service() => new(
        _db, _tenant, Accessor(), _time, new FakeTenantIdLookup(_knownTenants),
        new FakeStorePermissionChecker(allowAll: true),
        new StoreEntitlementGate(_entitlements), _tenantStatus);

    private async Task<StoreBranchDto> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        var store = await Service().CreateStoreAsync(
            new CreateStoreRequest("Karachi Kitchen", $"polygon-store-{++_setupCount}"));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        return branch.Value!;
    }

    [Fact]
    public async Task A_branch_defaults_to_radius_mode_with_no_polygon()
    {
        var branch = await SetupAsync();
        Assert.Equal("radius", branch.DeliveryAreaType);
        Assert.Null(branch.DeliveryPolygon);
    }

    [Fact]
    public async Task Switching_to_polygon_mode_persists_the_ring_and_reads_it_back()
    {
        var branch = await SetupAsync();
        var result = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, null, "polygon", Square));
        Assert.True(result.IsSuccess, result.Failure?.Message);
        Assert.Equal("polygon", result.Value!.DeliveryAreaType);
        Assert.Equal(Square, result.Value.DeliveryPolygon!);

        var reread = await Service().GetBranchAsync(branch.Id);
        Assert.Equal(Square, reread.Value!.DeliveryPolygon!);
    }

    [Fact]
    public async Task Polygon_mode_without_any_ring_is_a_validation_error()
    {
        var branch = await SetupAsync();
        var result = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, null, "polygon", null));
        Assert.False(result.IsSuccess);
        Assert.Equal("store.validation", result.Failure!.Code);
    }

    [Fact]
    public async Task A_polygon_with_two_points_or_an_out_of_range_point_is_a_validation_error()
    {
        var branch = await SetupAsync();
        var twoPoints = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, null, "polygon",
                new[] { new GeoPointDto(31.5m, 74.3m), new GeoPointDto(31.5m, 74.4m) }));
        Assert.Equal("store.validation", twoPoints.Failure!.Code);

        var outOfRange = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, null, "polygon",
                new[] { new GeoPointDto(91m, 74.3m), new GeoPointDto(31.5m, 74.4m), new GeoPointDto(31.6m, 74.35m) }));
        Assert.Equal("store.validation", outOfRange.Failure!.Code);
    }

    [Fact]
    public async Task An_unknown_area_type_is_a_validation_error()
    {
        var branch = await SetupAsync();
        var result = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, null, "hexagon", null));
        Assert.Equal("store.validation", result.Failure!.Code);
    }

    [Fact]
    public async Task Switching_back_to_radius_keeps_the_stored_ring_and_radius_stays_authoritative()
    {
        var branch = await SetupAsync();
        Assert.True((await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, null, "polygon", Square))).IsSuccess);

        // A pre-A6-shaped write (fee + radius only) flips the mode back
        // without wiping the drawn ring.
        var back = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, 5m));
        Assert.True(back.IsSuccess, back.Failure?.Message);
        Assert.Equal("radius", back.Value!.DeliveryAreaType);
        Assert.Equal(5m, back.Value.DeliveryRadiusKm);
        Assert.Equal(Square, back.Value.DeliveryPolygon!);

        // And polygon mode can be re-entered on the kept ring alone.
        var again = await Service().UpdateBranchDeliverySettingsAsync(branch.Id,
            new UpdateBranchDeliverySettingsRequest(150m, null, "polygon", null));
        Assert.True(again.IsSuccess, again.Failure?.Message);
        Assert.Equal(Square, again.Value!.DeliveryPolygon!);
    }
}
