using CoreKit.Delivery.Contracts;
using Xunit;

namespace CoreKit.Delivery.Tests;

/// <summary>
/// OB-06 delivery keep-complete guard + no-zones fail-closed (owner
/// default; no address-only opt-in): on an OPEN branch the last
/// channel / last turned-on area cannot be removed and delivery
/// cannot run without coverage or cash on delivery — suspend-first
/// is the escape. Draft configuration stays unrestricted, and a
/// quote with no area defined never answers unlimited.
/// </summary>
public sealed class DeliveryKeepCompleteTests
{
    private static DeliveryHarness ActiveBranch(
        bool hasOtherChannel = true, bool cashOnDelivery = true)
    {
        var h = new DeliveryHarness();
        h.Branches.Add(h.TenantId, h.BranchId,
            branchActive: true, hasOtherChannel: hasOtherChannel,
            cashOnDeliveryEnabled: cashOnDelivery);
        return h;
    }

    [Fact]
    public async Task Quote_DeliveryOnWithoutAnyArea_FailsClosedNeverUnlimited()
    {
        using var h = new DeliveryHarness();
        await h.EnableAsync(radius: null);

        var quote = await h.Service.QuoteAsync(h.TenantId, h.BranchId, 31.52m, 74.36m);

        Assert.False(quote.IsAvailable);
        Assert.Equal("no_delivery_area", quote.ReasonCode);
    }

    [Fact]
    public async Task ActiveBranch_EnableDeliveryWithoutCoverage_Refused()
    {
        using var h = ActiveBranch();

        var result = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null));

        Assert.False(result.IsSuccess);
        Assert.Equal("delivery.incomplete", result.Failure!.Code);
        Assert.Contains("delivery area", result.Failure.Message);
    }

    [Fact]
    public async Task ActiveBranch_EnableDeliveryWithRadiusInSameSave_Succeeds()
    {
        using var h = ActiveBranch();

        var result = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, 5m));

        Assert.True(result.IsSuccess, result.Failure?.Message);
    }

    [Fact]
    public async Task ActiveBranch_EnableDeliveryWithoutCod_Refused()
    {
        using var h = ActiveBranch(cashOnDelivery: false);

        var result = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, 5m));

        Assert.False(result.IsSuccess);
        Assert.Equal("delivery.incomplete", result.Failure!.Code);
        Assert.Contains("cash on delivery", result.Failure.Message);
    }

    [Fact]
    public async Task ActiveBranch_DisableLastChannel_Refused_OtherChannelAllows()
    {
        using var only = ActiveBranch(hasOtherChannel: false);
        await only.EnableAsync(radius: 5m);
        var refused = await only.Service.UpdateSettingsAsync(only.BranchId,
            new UpdateDeliverySettingsRequest(false, 150m, 5m));
        Assert.False(refused.IsSuccess);
        Assert.Equal("delivery.incomplete", refused.Failure!.Code);

        using var multi = ActiveBranch(hasOtherChannel: true);
        await multi.EnableAsync(radius: 5m);
        var allowed = await multi.Service.UpdateSettingsAsync(multi.BranchId,
            new UpdateDeliverySettingsRequest(false, 150m, 5m));
        Assert.True(allowed.IsSuccess, allowed.Failure?.Message);
    }

    [Fact]
    public async Task ActiveBranch_ClearingRadiusWhileDeliveryOn_Refused()
    {
        using var h = ActiveBranch();
        await h.EnableAsync(radius: 5m);

        var cleared = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null));

        Assert.False(cleared.IsSuccess);
        Assert.Equal("delivery.incomplete", cleared.Failure!.Code);
    }

    [Fact]
    public async Task ActiveBranch_LastActiveArea_CannotDeleteOrSwitchOff()
    {
        using var h = ActiveBranch();
        await h.EnableAsync(radius: 5m);
        var zones = await h.Service.ListZonesAsync(h.BranchId);
        var zone = Assert.Single(zones.Value!.Zones);
        Assert.True(zone.IsActive);

        var off = await h.Service.SetZoneActiveAsync(h.BranchId, zone.Id, false);
        Assert.False(off.IsSuccess);
        Assert.Equal("delivery.incomplete", off.Failure!.Code);

        var update = await h.Service.UpdateZoneAsync(h.BranchId, zone.Id,
            new UpdateDeliveryZoneRequest(zone.Name, DeliveryZoneShapeTypes.Circle,
                null, 5m, IsActive: false));
        Assert.False(update.IsSuccess);
        Assert.Equal("delivery.incomplete", update.Failure!.Code);

        var delete = await h.Service.DeleteZoneAsync(h.BranchId, zone.Id);
        Assert.False(delete.IsSuccess);
        Assert.Equal("delivery.incomplete", delete.Failure!.Code);

        // With a second active area, switching the first off is fine.
        var second = await h.Service.CreateZoneAsync(h.BranchId,
            new CreateDeliveryZoneRequest("Second", DeliveryZoneShapeTypes.Circle, null, 3m));
        Assert.True(second.IsSuccess, second.Failure?.Message);
        var offNow = await h.Service.SetZoneActiveAsync(h.BranchId, zone.Id, false);
        Assert.True(offNow.IsSuccess, offNow.Failure?.Message);
    }

    [Fact]
    public async Task DraftBranch_ConfigurationUnrestricted()
    {
        // Harness default branch is not Active: enabling without
        // coverage and removing areas stays legal while configuring;
        // the activation gate names the missing area instead.
        using var h = new DeliveryHarness();
        var enabled = await h.Service.UpdateSettingsAsync(h.BranchId,
            new UpdateDeliverySettingsRequest(true, 150m, null));
        Assert.True(enabled.IsSuccess, enabled.Failure?.Message);

        await h.EnableAsync(radius: 5m);
        var zones = await h.Service.ListZonesAsync(h.BranchId);
        var zone = Assert.Single(zones.Value!.Zones);
        var delete = await h.Service.DeleteZoneAsync(h.BranchId, zone.Id);
        Assert.True(delete.IsSuccess, delete.Failure?.Message);
    }
}
