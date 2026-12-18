using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Delivery service-area validation (D-120, F4): in the ONE shared
/// CreateOrderAsync — after eligibility and the ordering-settings read,
/// before pricing — a Delivery order against a branch with a configured
/// radius must carry customer coordinates within that radius of the branch
/// marker (GeoDistance, CoreKit.Store.Contracts). Coordinates are Lahore
/// (31.5204, 74.3587) for the branch, a point ≈ 1.11 km north for "inside",
/// and Karachi (≈ 1033 km) for "outside". Same harness shape as
/// OrdersMoneyCompositionTests. OB-06 (2026-12-17): there is no
/// address-only/unlimited posture in the real module — delivery on with
/// no area defined fails closed (quote no_delivery_area). The no-radius
/// facts below run in the fake's explicit AreaConfigured harness posture
/// (a configured area admitting the address); the no-area facts set
/// AreaConfigured=false and pin the fail-closed refusal.
/// </summary>
public sealed class OrdersDeliveryAreaTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly OrdersDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly FakeStoreGateway _stores = new();
    private readonly FakeStorePublicLookup _lookup = new();
    private readonly FakeCatalogOrderValidator _validator = new();
    private readonly FakeStoreAvailability _availability = new();
    private readonly FakeOrdersPermissionChecker _permissions = new(allowAll: true);
    private readonly FakeOrdersTenantStatusChecker _tenantStatus = new();
    private readonly FakeCatalogPublishedMenuReader _menuReader = new();
    private readonly FakeBranchOrderingSettingsReader _settings = new();

    // The branch marker: Lahore. Inside ≈ 1.11 km north; outside = Karachi.
    private const decimal BranchLat = 31.5204m, BranchLon = 74.3587m;
    private const decimal NearLat = 31.5304m, NearLon = 74.3587m;
    private const decimal FarLat = 24.8607m, FarLon = 67.0011m;

    public OrdersDeliveryAreaTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings);

    private void ConfigureRadius(decimal? radius, bool withMarker = true)
    {
        _settings.DeliveryRadiusKm = radius;
        _settings.Latitude = withMarker ? BranchLat : null;
        _settings.Longitude = withMarker ? BranchLon : null;
    }

    private static CreateStaffOrderRequest Delivery(OrdersScenario s, string key,
        OrderChannel channel = OrderChannel.Staff, decimal? lat = null, decimal? lon = null)
        => OrdersSeed.StaffRequest(s, key, channel: channel, orderType: OrderType.Delivery) with
        {
            DeliveryAddress = "House 1, Street 2",
            DeliveryLatitude = lat,
            DeliveryLongitude = lon
        };

    // ------------------------------------------- configured area, no radius

    [Fact]
    public async Task Configured_area_without_radius_accepts_a_delivery_order_without_coordinates()
    {
        ConfigureRadius(null);
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-none-1"));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Null(result.Value!.DeliveryLatitude);
        Assert.Null(result.Value.DeliveryDistanceKm);
    }

    [Fact]
    public async Task Configured_area_without_radius_accepts_coordinates_and_snapshots_the_distance()
    {
        ConfigureRadius(null);
        var s = Build();

        // Karachi is ~1033 km away: the harness area is configured and
        // carries no radius restriction, so the order is accepted and the
        // computed distance is still snapshotted as placement evidence.
        // (A branch with NO area at all refuses — see the OB-06 facts.)
        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-none-2", lat: FarLat, lon: FarLon));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(FarLat, result.Value!.DeliveryLatitude);
        Assert.Equal(FarLon, result.Value.DeliveryLongitude);
        Assert.Equal(1033.00m, result.Value.DeliveryDistanceKm);
    }

    // ------------------------------------------------- OB-06 no area at all

    [Fact]
    public async Task No_delivery_area_defined_fails_closed_on_the_staff_plane()
    {
        ConfigureRadius(null);
        var s = Build();
        s.Delivery.AreaConfigured = false;

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-unset-1", lat: NearLat, lon: NearLon));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.delivery_area_not_set", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
        Assert.Contains("has not set its delivery area", result.Failure.Message);
    }

    [Fact]
    public async Task No_delivery_area_defined_fails_closed_without_coordinates_too()
    {
        ConfigureRadius(null);
        var s = Build();
        s.Delivery.AreaConfigured = false;

        // Address-only is not a posture: a bare address never quotes.
        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-unset-2"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.delivery_area_not_set", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task No_delivery_area_defined_fails_closed_on_the_public_plane()
    {
        ConfigureRadius(null);
        var s = Build();
        s.Delivery.AreaConfigured = false;

        var result = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "area-unset-pub") with
            {
                OrderType = OrderType.Delivery,
                DeliveryAddress = "House 1, Street 2",
                DeliveryLatitude = NearLat,
                DeliveryLongitude = NearLon
            });

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.delivery_area_not_set", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    // --------------------------------------------------------------- inside

    [Fact]
    public async Task Inside_the_radius_is_accepted_and_the_distance_is_snapshotted()
    {
        ConfigureRadius(5m);
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-in-1", lat: NearLat, lon: NearLon));

        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.Equal(NearLat, result.Value!.DeliveryLatitude);
        Assert.Equal(NearLon, result.Value.DeliveryLongitude);
        // ≈ 1.11 km north of the branch marker, stored at the column's 2dp.
        Assert.Equal(1.11m, result.Value.DeliveryDistanceKm);
    }

    // -------------------------------------------------------------- outside

    [Fact]
    public async Task Outside_the_radius_is_refused_on_the_staff_plane()
    {
        ConfigureRadius(5m);
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-out-1", lat: FarLat, lon: FarLon));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.delivery_out_of_area", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Outside_the_radius_is_refused_on_the_WhatsApp_plane_through_the_same_path()
    {
        ConfigureRadius(5m);
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(
            Delivery(s, "area-out-wa", channel: OrderChannel.WhatsApp, lat: FarLat, lon: FarLon));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.delivery_out_of_area", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Outside_the_radius_on_the_public_plane_passes_through_and_does_not_collapse_to_not_found()
    {
        ConfigureRadius(5m);
        var s = Build();

        var result = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "area-out-pub") with
            {
                OrderType = OrderType.Delivery,
                DeliveryAddress = "House 1, Street 2",
                DeliveryLatitude = FarLat,
                DeliveryLongitude = FarLon
            });

        Assert.False(result.IsSuccess);
        // NOT orders.not_found: an area refusal is not an existence signal.
        Assert.Equal("orders.delivery_out_of_area", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    // ------------------------------------------------------ missing / broken

    [Fact]
    public async Task A_radius_with_no_customer_coordinates_is_a_validation_failure()
    {
        ConfigureRadius(5m);
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-missing-1"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task A_radius_with_no_branch_marker_fails_closed_as_out_of_area()
    {
        ConfigureRadius(5m, withMarker: false);
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-nomarker-1", lat: NearLat, lon: NearLon));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.delivery_out_of_area", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task A_half_coordinate_pair_is_a_validation_failure()
    {
        ConfigureRadius(null);
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-half-1", lat: NearLat, lon: null));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task An_out_of_range_coordinate_is_a_validation_failure_never_a_500()
    {
        ConfigureRadius(null);
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-range-1", lat: 91m, lon: NearLon));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    // --------------------------------------------------------- non-Delivery

    [Fact]
    public async Task Non_delivery_orders_are_never_geo_checked()
    {
        ConfigureRadius(5m);
        var s = Build();

        // Takeaway with no coordinates at all passes despite the radius...
        var noCoords = await s.Service.CreateStaffOrderAsync(OrdersSeed.StaffRequest(s, "area-take-1"));
        Assert.True(noCoords.IsSuccess, noCoords.Failure?.Code);
        Assert.Null(noCoords.Value!.DeliveryDistanceKm);

        // ...and a Takeaway order carrying far-away coordinates is equally
        // untouched by the area rule (coordinates snapshot only for Delivery).
        var farCoords = await s.Service.CreateStaffOrderAsync(
            OrdersSeed.StaffRequest(s, "area-take-2") with { DeliveryLatitude = FarLat, DeliveryLongitude = FarLon });
        Assert.True(farCoords.IsSuccess, farCoords.Failure?.Code);
        Assert.Null(farCoords.Value!.DeliveryLatitude);
    }

    // ------------------------------------------------------------ fingerprint

    [Fact]
    public async Task Replaying_a_key_with_a_different_delivery_location_is_an_idempotency_conflict()
    {
        ConfigureRadius(50m);
        var s = Build();

        var first = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-fp-1", lat: NearLat, lon: NearLon));
        Assert.True(first.IsSuccess, first.Failure?.Code);

        // Same key, same details: the existing order comes back.
        var replay = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-fp-1", lat: NearLat, lon: NearLon));
        Assert.True(replay.IsSuccess, replay.Failure?.Code);
        Assert.Equal(first.Value!.Id, replay.Value!.Id);

        // Same key, moved location: a key reuse, not a replay.
        var moved = await s.Service.CreateStaffOrderAsync(Delivery(s, "area-fp-1", lat: 31.5404m, lon: NearLon));
        Assert.False(moved.IsSuccess);
        Assert.Equal("orders.idempotency_conflict", moved.Failure!.Code);
        Assert.Equal(409, moved.Failure.HttpStatus);
    }
}
