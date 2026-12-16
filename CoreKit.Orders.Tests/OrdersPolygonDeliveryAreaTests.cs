using CoreKit.Delivery.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using CoreKit.Orders.Tests.Support;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Polygon delivery service areas (completion program, A6): in the SAME
/// CreateOrderAsync seam as the D-120 radius check — after eligibility
/// and the ordering-settings read, before pricing — a Delivery order
/// against a branch whose area type is "polygon" is validated with
/// GeoPolygon.Contains against the branch's drawn ring, and every
/// refusal is the SAME orders.delivery_out_of_area (409) the radius
/// produces. The polygon replaces the radius entirely while active:
/// a set radius is ignored in polygon mode, and a point inside the
/// radius but outside the ring is refused. Same harness shape as
/// OrdersDeliveryAreaTests.
/// </summary>
public sealed class OrdersPolygonDeliveryAreaTests : IDisposable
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

    // The drawn square: lng 74.34–74.38, lat 31.50–31.54 around Lahore.
    private static readonly GeoPointDto[] Square =
    {
        new(31.50m, 74.34m), new(31.50m, 74.38m), new(31.54m, 74.38m), new(31.54m, 74.34m)
    };
    private const decimal InsideLat = 31.52m, InsideLon = 74.36m;
    private const decimal EdgeLat = 31.50m, EdgeLon = 74.36m;   // on the south edge
    private const decimal OutsideLat = 31.60m, OutsideLon = 74.36m;
    private const decimal FarLat = 24.8607m, FarLon = 67.0011m; // Karachi

    public OrdersPolygonDeliveryAreaTests()
    {
        _connection.Open();
        _db = new OrdersDbContext(_testDb.Builder<OrdersDbContext>(_connection).Options, _tenant);
        _db.Database.EnsureCreated();
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); _testDb.Dispose(); }

    private OrdersScenario Build() => OrdersSeed.Build(
        _db, _tenant, _time, _actor, _stores, _lookup, _validator, _availability, _menuReader,
        _permissions, _tenantStatus, _settings);

    private void ConfigurePolygon(IReadOnlyList<GeoPointDto>? polygon = null)
    {
        _settings.DeliveryAreaType = "polygon";
        _settings.DeliveryPolygon = polygon ?? Square;
        // The branch marker sits at the square's centre: radius-mode
        // distance evidence still computes, but the polygon governs.
        _settings.Latitude = InsideLat;
        _settings.Longitude = InsideLon;
    }

    private static CreateStaffOrderRequest Delivery(OrdersScenario s, string key,
        decimal? lat = null, decimal? lon = null)
        => OrdersSeed.StaffRequest(s, key, orderType: OrderType.Delivery) with
        {
            DeliveryAddress = "House 1, Street 2",
            DeliveryLatitude = lat,
            DeliveryLongitude = lon
        };

    [Fact]
    public async Task Inside_the_polygon_is_accepted()
    {
        ConfigurePolygon();
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "poly-in-1", InsideLat, InsideLon));

        Assert.True(result.IsSuccess, result.Failure?.Code);
    }

    [Fact]
    public async Task On_the_polygon_boundary_is_accepted()
    {
        ConfigurePolygon();
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "poly-edge-1", EdgeLat, EdgeLon));

        Assert.True(result.IsSuccess, result.Failure?.Code);
    }

    [Fact]
    public async Task Outside_the_polygon_is_refused_with_the_radius_error_code()
    {
        ConfigurePolygon();
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "poly-out-1", OutsideLat, OutsideLon));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.delivery_out_of_area", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Outside_the_polygon_on_the_public_plane_does_not_collapse_to_not_found()
    {
        ConfigurePolygon();
        var s = Build();

        var result = await s.Service.PlacePublicOrderAsync(OrdersSeed.Slug, OrdersSeed.BranchCode,
            OrdersSeed.PublicRequest(s, "poly-out-pub") with
            {
                OrderType = OrderType.Delivery,
                DeliveryAddress = "House 1, Street 2",
                DeliveryLatitude = FarLat,
                DeliveryLongitude = FarLon
            });

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.delivery_out_of_area", result.Failure!.Code);
        Assert.Equal(409, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Polygon_mode_without_customer_coordinates_is_a_validation_failure()
    {
        ConfigurePolygon();
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "poly-missing-1"));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.validation", result.Failure!.Code);
        Assert.Equal(400, result.Failure.HttpStatus);
    }

    [Fact]
    public async Task Polygon_mode_with_no_ring_configured_fails_closed_as_out_of_area()
    {
        // A branch flipped to polygon mode whose ring never arrived is a
        // configuration error — fail closed like a radius with no marker.
        _settings.DeliveryAreaType = "polygon";
        _settings.DeliveryPolygon = null;
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "poly-noring-1", InsideLat, InsideLon));

        Assert.False(result.IsSuccess);
        Assert.Equal("orders.delivery_out_of_area", result.Failure!.Code);
    }

    [Fact]
    public async Task In_polygon_mode_a_configured_radius_is_ignored()
    {
        ConfigurePolygon();
        // A 0.5 km radius around the centre would refuse the inside
        // point's neighbour; the polygon governs instead — the point is
        // inside the ring, so the order is accepted.
        _settings.DeliveryRadiusKm = 0.5m;
        var s = Build();

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "poly-radius-ignored", 31.535m, 74.375m));

        Assert.True(result.IsSuccess, result.Failure?.Code);
    }

    [Fact]
    public async Task Radius_mode_is_unchanged_when_a_polygon_is_also_stored()
    {
        // The A6 backward-compatibility pin: a stored ring under radius
        // mode changes nothing — the radius governs exactly as D-120.
        _settings.DeliveryAreaType = "radius";
        _settings.DeliveryPolygon = Square;
        _settings.DeliveryRadiusKm = 5m;
        _settings.Latitude = InsideLat;
        _settings.Longitude = InsideLon;
        var s = Build();

        var inside = await s.Service.CreateStaffOrderAsync(Delivery(s, "poly-radiusmode-in", InsideLat, InsideLon));
        Assert.True(inside.IsSuccess, inside.Failure?.Code);

        var outside = await s.Service.CreateStaffOrderAsync(Delivery(s, "poly-radiusmode-out", FarLat, FarLon));
        Assert.False(outside.IsSuccess);
        Assert.Equal("orders.delivery_out_of_area", outside.Failure!.Code);
    }

    [Fact]
    public async Task Matched_zone_is_snapshotted_and_survives_zone_deletion()
    {
        ConfigurePolygon();
        var s = Build();
        var zoneId = Guid.NewGuid();
        s.Delivery.MatchedZoneId = zoneId;
        s.Delivery.MatchedZoneName = "City centre";

        var result = await s.Service.CreateStaffOrderAsync(Delivery(s, "zone-snap-1", InsideLat, InsideLon));
        Assert.True(result.IsSuccess, result.Failure?.Code);

        // The zone is then deleted/renamed in Delivery: the order keeps
        // the id + name + fee + coordinates it was placed with.
        s.Delivery.MatchedZoneId = null;
        s.Delivery.MatchedZoneName = null;
        var order = await _db.Orders.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(zoneId, order.DeliveryZoneId);
        Assert.Equal("City centre", order.DeliveryZoneName);
        Assert.Equal(InsideLat, order.DeliveryLatitude);
        Assert.Equal(InsideLon, order.DeliveryLongitude);
    }
}
