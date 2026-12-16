using CoreKit.Delivery.Contracts;
using Xunit;

namespace CoreKit.Delivery.Tests;

/// <summary>Branch delivery settings: the former Store delivery-settings +
/// channels delivery leg, now Delivery-owned (fee/radius/polygon validation
/// parity, enable entitlement flip, closed freeze, keep-the-ring).</summary>
public sealed class DeliverySettingsTests
{
    private static readonly GeoPointDto[] Square =
    {
        new(31.50m, 74.34m), new(31.50m, 74.38m), new(31.54m, 74.38m), new(31.54m, 74.34m)
    };

    [Fact]
    public async Task Defaults_are_disabled_free_and_radius()
    {
        using var h = new DeliveryHarness();
        var result = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.True(result.IsSuccess, result.Failure?.Code);
        Assert.False(result.Value!.Enabled);
        Assert.Equal(0m, result.Value.DeliveryFeeAmount);
        Assert.Null(result.Value.DeliveryRadiusKm);
        Assert.Equal("radius", result.Value.DeliveryAreaType);
        Assert.Null(result.Value.DeliveryPolygon);
        Assert.Equal(31.5204m, result.Value.BranchLatitude);
    }

    [Fact]
    public async Task Update_persists_and_rereads()
    {
        using var h = new DeliveryHarness();
        var saved = await h.EnableAsync(150m, 5.5m);
        Assert.True(saved.Enabled);
        Assert.Equal(150m, saved.DeliveryFeeAmount);
        Assert.Equal(5.5m, saved.DeliveryRadiusKm);
        var reread = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.Equal(150m, reread.Value!.DeliveryFeeAmount);
        Assert.Equal(5.5m, reread.Value.DeliveryRadiusKm);
        // Fresh permission check on the write.
        Assert.Contains(DeliveryPermissionNames.SettingsManage, h.Permissions.FreshChecks);
    }

    [Fact]
    public async Task Clearing_the_radius_keeps_the_fee()
    {
        using var h = new DeliveryHarness();
        await h.EnableAsync(150m, 5.5m);
        var cleared = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null));
        Assert.True(cleared.IsSuccess, cleared.Failure?.Code);
        Assert.Null(cleared.Value!.DeliveryRadiusKm);
        Assert.Equal(150m, cleared.Value.DeliveryFeeAmount);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10.005)]
    public async Task Invalid_fee_is_a_validation_failure(decimal fee)
    {
        using var h = new DeliveryHarness();
        var result = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, fee, null));
        Assert.False(result.IsSuccess);
        Assert.Equal("delivery.validation", result.Failure!.Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(100.01)] // over the default Delivery:MaxZoneRadiusMeters cap (100 km)
    [InlineData(5.555)]
    public async Task Invalid_radius_is_a_validation_failure(decimal radius)
    {
        using var h = new DeliveryHarness();
        var result = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 0m, radius));
        Assert.False(result.IsSuccess);
        Assert.Equal("delivery.validation", result.Failure!.Code);
    }

    [Fact]
    public async Task Radius_at_the_cap_is_accepted()
    {
        using var h = new DeliveryHarness();
        var saved = await h.EnableAsync(0m, 100m);
        Assert.Equal(100m, saved.DeliveryRadiusKm);
    }

    [Fact]
    public async Task Enabling_without_entitlement_is_refused_but_disabling_is_always_allowed()
    {
        using var h = new DeliveryHarness();
        h.Entitlement.Entitled = false;
        var denied = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null));
        Assert.False(denied.IsSuccess);
        Assert.Equal("delivery.channel_not_entitled", denied.Failure!.Code);
        Assert.Equal(403, denied.Failure.HttpStatus);

        // Configure while disabled: no entitlement needed.
        var configured = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(false, 150m, 5m));
        Assert.True(configured.IsSuccess, configured.Failure?.Code);
    }

    [Fact]
    public async Task Already_enabled_settings_survive_entitlement_loss()
    {
        using var h = new DeliveryHarness();
        await h.EnableAsync(150m, 5m);
        h.Entitlement.Entitled = false;
        var updated = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 200m, 6m));
        Assert.True(updated.IsSuccess, updated.Failure?.Code);
        Assert.Equal(200m, updated.Value!.DeliveryFeeAmount);
        var disabled = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(false, 200m, 6m));
        Assert.True(disabled.IsSuccess, disabled.Failure?.Code);
        Assert.False(disabled.Value!.Enabled);
    }

    [Fact]
    public async Task Polygon_mode_requires_a_ring_and_keeps_it_when_null()
    {
        using var h = new DeliveryHarness();
        var noRing = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null, "polygon", null));
        Assert.False(noRing.IsSuccess);
        Assert.Equal("delivery.validation", noRing.Failure!.Code);

        var saved = await h.EnableAsync(150m, null, "polygon", Square);
        Assert.Equal("polygon", saved.DeliveryAreaType);
        Assert.Equal(Square, saved.DeliveryPolygon!);

        // Back to radius with a null polygon: the stored ring is kept.
        var back = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, 5m));
        Assert.True(back.IsSuccess, back.Failure?.Code);
        Assert.Equal("radius", back.Value!.DeliveryAreaType);
        Assert.Equal(Square, back.Value.DeliveryPolygon!);

        // Polygon mode re-entered on the kept ring alone.
        var again = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null, "polygon", null));
        Assert.True(again.IsSuccess, again.Failure?.Code);
        Assert.Equal(Square, again.Value!.DeliveryPolygon!);
    }

    [Theory]
    [InlineData("hexagon")]
    public async Task Unknown_area_type_is_a_validation_failure(string area)
    {
        using var h = new DeliveryHarness();
        var result = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null, area, null));
        Assert.Equal("delivery.validation", result.Failure!.Code);
    }

    [Fact]
    public async Task A_polygon_with_two_points_or_out_of_range_point_is_refused()
    {
        using var h = new DeliveryHarness();
        var two = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null, "polygon",
                new[] { new GeoPointDto(31.5m, 74.3m), new GeoPointDto(31.5m, 74.4m) }));
        Assert.Equal("delivery.validation", two.Failure!.Code);
        var range = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null, "polygon",
                new[] { new GeoPointDto(91m, 74.3m), new GeoPointDto(31.5m, 74.4m), new GeoPointDto(31.6m, 74.35m) }));
        Assert.Equal("delivery.validation", range.Failure!.Code);
    }

    [Fact]
    public async Task Closed_branch_and_closed_store_freeze_settings()
    {
        using var h = new DeliveryHarness();
        var closedBranch = Guid.NewGuid();
        h.Branches.Add(h.TenantId, closedBranch, branchClosed: true);
        var branchResult = await h.Service.UpdateSettingsAsync(closedBranch,
            new UpdateDeliverySettingsRequest(false, 150m, null));
        Assert.Equal("delivery.invalid_transition", branchResult.Failure!.Code);
        Assert.Equal(409, branchResult.Failure.HttpStatus);
        Assert.Contains("Closed branch", branchResult.Failure.Message);

        var closedStore = Guid.NewGuid();
        h.Branches.Add(h.TenantId, closedStore, storeClosed: true);
        var storeResult = await h.Service.UpdateSettingsAsync(closedStore,
            new UpdateDeliverySettingsRequest(false, 150m, null));
        Assert.Equal("delivery.invalid_transition", storeResult.Failure!.Code);
        Assert.Contains("store is Closed", storeResult.Failure.Message);
    }

    [Fact]
    public async Task Foreign_branch_is_not_found_and_permission_is_required()
    {
        using var h = new DeliveryHarness();
        var missing = await h.Service.UpdateSettingsAsync(Guid.NewGuid(),
            new UpdateDeliverySettingsRequest(false, 150m, null));
        Assert.Equal("delivery.not_found", missing.Failure!.Code);
        Assert.Equal(404, missing.Failure.HttpStatus);

        h.Permissions.AllowAll = false;
        var denied = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.Equal("delivery.forbidden", denied.Failure!.Code);
    }

    [Fact]
    public async Task Suspended_tenant_is_refused()
    {
        using var h = new DeliveryHarness();
        h.TenantStatus.Active = false;
        var result = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.Equal("delivery.tenant_suspended", result.Failure!.Code);
    }

    [Fact]
    public async Task Settings_read_admits_orders_view_but_write_stays_store_manage()
    {
        using var h = new DeliveryHarness();
        await h.EnableAsync();
        h.Permissions.AllowAll = false;
        h.Permissions.Allowed.Add(DeliveryPermissionNames.BoardView);

        var read = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.True(read.IsSuccess, read.Failure?.Code);
        Assert.True(read.Value!.Enabled);

        var write = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(false, 150m, null));
        Assert.Equal("delivery.forbidden", write.Failure!.Code);

        h.Permissions.Allowed.Clear();
        var denied = await h.Service.GetSettingsAsync(h.BranchId);
        Assert.Equal("delivery.forbidden", denied.Failure!.Code);
    }

    [Fact]
    public async Task Batch_settings_reader_uses_one_branch_query()
    {
        using var h = new DeliveryHarness();
        var second = Guid.NewGuid();
        h.Branches.Add(h.TenantId, second);
        var batch = await h.Service.GetSettingsForBranchesSystemAsync(
            h.TenantId, new[] { h.BranchId, second, Guid.NewGuid() });
        Assert.Equal(2, batch.Count);
        Assert.Equal(1, h.Branches.BatchCalls);
    }

    [Fact]
    public async Task System_reader_returns_defaults_and_null_for_missing_branch()
    {
        using var h = new DeliveryHarness();
        var defaults = await h.Service.GetSettingsForBranchSystemAsync(h.TenantId, h.BranchId);
        Assert.NotNull(defaults);
        Assert.False(defaults!.Enabled);
        Assert.Null(await h.Service.GetSettingsForBranchSystemAsync(h.TenantId, Guid.NewGuid()));
        var batch = await h.Service.GetSettingsForBranchesSystemAsync(
            h.TenantId, new[] { h.BranchId, Guid.NewGuid() });
        Assert.Single(batch);
        Assert.True(batch.ContainsKey(h.BranchId));
    }
}
