using CoreKit.Delivery.Contracts;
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
/// Public delivery economics (D-125, B-08): the public branch projection
/// carries the branch's delivery fee and service-area radius, and the
/// public profile carries the store's tax rate — projected from the SAME
/// columns Orders charge from (the ordering-settings reader), so the fee
/// shown is the fee charged by construction. Display only: placement
/// stays server-priced. Same harness shape as StorePublicProfileTests.
/// </summary>
public sealed class StorePublicPricingTests : IDisposable
{
    private static readonly DateTime Instant = new(2026, 12, 5, 7, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestDb _testDb = TestDb.Create();
    private readonly DbContextOptions<StoreDbContext> _options;
    private readonly StoreDbContext _db;
    private readonly TestTenant _tenant = new();
    private readonly TestTime _time = new() { Now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero) };
    private readonly Guid _actor = Guid.NewGuid();
    private readonly HashSet<Guid> _knownTenants = new();
    private readonly FakeSubscriptionEntitlementReader _entitlements = new();
    private readonly FakeStoreTenantStatusChecker _tenantStatus = new();
    private int _setupCount;
    private readonly FakeDeliveryService _delivery = new();

    public StorePublicPricingTests()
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
        new StoreEntitlementGate(_entitlements), _tenantStatus, delivery: _delivery);

    private StoreResolver Resolver() => new(_db, _tenantStatus, new StoreEntitlementGate(_entitlements), delivery: _delivery);

    /// <summary>An Active, public store with one Active branch, returned
    /// with its slug.</summary>
    private async Task<(Guid TenantId, string Slug, StoreBranchDto Branch)> SetupAsync()
    {
        var tenantId = Guid.NewGuid();
        _knownTenants.Add(tenantId);
        _tenant.Id = tenantId;
        _entitlements.ScriptNumeric(StoreFeatureKeys.MaxBranches, 5);
        var slug = $"pricing-store-{++_setupCount}";
        var store = await Service().CreateStoreAsync(new CreateStoreRequest("Karachi Kitchen", slug));
        Assert.True(store.IsSuccess, store.Failure?.Message);
        var profile = await Service().UpdateProfileAsync(new UpdateStoreProfileRequest(
            "Karachi Kitchen", null, null, "+92 300 1234567", null, null, null, "PKR", "en-PK",
            IsPublic: true, StoreBusinessType.Restaurant));
        Assert.True(profile.IsSuccess, profile.Failure?.Message);
        Assert.True((await Service().ActivateAsync(new ChangeStoreStatusRequest())).IsSuccess);
        var branch = await Service().CreateBranchAsync(new CreateBranchRequest("Main Branch"));
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        await CompletenessSeed.OpenBranchAsync(Service(), _entitlements, branch.Value!.Id);
        return (tenantId, slug, branch.Value!);
    }

    [Fact]
    public async Task The_public_branch_shows_the_delivery_fee_radius_and_the_profile_the_tax_rate()
    {
        var (_, slug, branch) = await SetupAsync();
        Assert.True((await Service().UpdateStoreTaxAsync(new UpdateStoreTaxRequest(16m))).IsSuccess);
        Assert.True((await _delivery.UpdateSettingsAsync(branch.Id,
            new UpdateDeliverySettingsRequest(true, 150m, 5.5m))).IsSuccess);

        var profile = await ((IStorePublicProfile)Resolver()).GetPublicProfileAsync(slug, Instant);

        Assert.NotNull(profile);
        Assert.Equal(16m, profile!.TaxRatePercent);
        var main = Assert.Single(profile.Branches);
        Assert.Equal(150m, main.DeliveryFeeAmount);
        Assert.Equal(5.5m, main.DeliveryRadiusKm);
    }

    [Fact]
    public async Task The_fee_shown_is_the_fee_the_delivery_settings_charge()
    {
        var (tenantId, slug, branch) = await SetupAsync();
        Assert.True((await _delivery.UpdateSettingsAsync(branch.Id,
            new UpdateDeliverySettingsRequest(true, 275m, null))).IsSuccess);

        var shown = Assert.Single(
            (await ((IStorePublicProfile)Resolver()).GetPublicBranchesAsync(slug, Instant))!);
        var charged = await _delivery.GetSettingsForBranchSystemAsync(tenantId, branch.Id);

        Assert.NotNull(charged);
        Assert.Equal(charged!.DeliveryFeeAmount, shown.DeliveryFeeAmount);
        Assert.Equal(275m, shown.DeliveryFeeAmount);
        // A null radius projects as null: "area check off" semantics unchanged.
        Assert.Null(shown.DeliveryRadiusKm);
        Assert.Null(charged.DeliveryRadiusKm);
    }

    [Fact]
    public async Task An_unconfigured_branch_shows_free_delivery_and_no_tax()
    {
        var (_, slug, _) = await SetupAsync();

        var profile = await ((IStorePublicProfile)Resolver()).GetPublicProfileAsync(slug, Instant);

        Assert.NotNull(profile);
        Assert.Equal(0m, profile!.TaxRatePercent);
        var main = Assert.Single(profile.Branches);
        Assert.Equal(0m, main.DeliveryFeeAmount); // free delivery, as placement would charge
        Assert.Null(main.DeliveryRadiusKm);
    }

    [Fact]
    public async Task B9_polygon_delivery_area_is_projected_publicly_for_validate_first()
    {
        var (_, slug, branch) = await SetupAsync();
        var square = new[]
        {
            new GeoPointDto(31.50m, 74.34m), new GeoPointDto(31.50m, 74.38m),
            new GeoPointDto(31.54m, 74.38m), new GeoPointDto(31.54m, 74.34m)
        };
        Assert.True((await _delivery.UpdateSettingsAsync(branch.Id,
            new UpdateDeliverySettingsRequest(true, 150m, null, DeliveryAreaTypes.Polygon, square))).IsSuccess);

        var main = Assert.Single(
            (await ((IStorePublicProfile)Resolver()).GetPublicBranchesAsync(slug, Instant))!);
        Assert.Equal("polygon", main.DeliveryAreaType);
        Assert.Equal(square, main.DeliveryPolygon!);

        // Back to radius: ring no longer projected (radius governs).
        Assert.True((await _delivery.UpdateSettingsAsync(branch.Id,
            new UpdateDeliverySettingsRequest(true, 150m, 5m, DeliveryAreaTypes.Radius, null))).IsSuccess);
        var radius = Assert.Single(
            (await ((IStorePublicProfile)Resolver()).GetPublicBranchesAsync(slug, Instant))!);
        Assert.Equal("radius", radius.DeliveryAreaType);
        Assert.Null(radius.DeliveryPolygon);
    }

    [Fact]
    public async Task The_single_branch_read_carries_the_same_pricing_projection()
    {
        var (_, slug, branch) = await SetupAsync();
        Assert.True((await _delivery.UpdateSettingsAsync(branch.Id,
            new UpdateDeliverySettingsRequest(true, 150m, 5.5m))).IsSuccess);

        var shown = await ((IStorePublicProfile)Resolver()).GetPublicBranchAsync(slug, branch.Code, Instant);

        Assert.NotNull(shown);
        Assert.Equal(150m, shown!.DeliveryFeeAmount);
        Assert.Equal(5.5m, shown.DeliveryRadiusKm);
    }
}
