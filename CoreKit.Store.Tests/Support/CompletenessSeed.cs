using CoreKit.Store.Contracts;
using CoreKit.Store.Services;
using Xunit;

namespace CoreKit.Store.Tests.Support;

/// <summary>
/// Completeness-before-public gate (2026-12-10): a branch may open only when
/// complete (address, map pin, contact, hours, a way to order, delivery area
/// when delivery is on, a way to pay) and a store only with business type,
/// contact. (An Active store with no open branch still resolves
/// per STR-FR-008; the workspace checklist blocks Start until a branch opens.) Suites that activate a branch/store
/// incidentally (to reach the behaviour they actually test) complete the
/// branch through here instead of weakening the gate.
/// </summary>
internal static class CompletenessSeed
{
    /// <summary>Scripts the takeaway entitlement and completes the branch via
    /// the public service operations (takeaway only, so no delivery area is
    /// needed). Store contact must already exist, or pass a branch phone.</summary>
    public static async Task CompleteBranchAsync(
        StoreService service, FakeSubscriptionEntitlementReader entitlements, Guid branchId)
    {
        entitlements.ScriptBoolean("ordering.takeaway", true);
        var branch = await service.GetBranchAsync(branchId);
        Assert.True(branch.IsSuccess, branch.Failure?.Message);
        // Contact: only fill what is missing — never overwrite a branch's own
        // override, and leave inheritance alone when the store has a number.
        var store = await service.GetCurrentStoreAsync();
        var storeHasContact = store.IsSuccess
            && (!string.IsNullOrWhiteSpace(store.Value!.Phone)
                || !string.IsNullOrWhiteSpace(store.Value.WhatsAppNumber));
        if (!storeHasContact
            && string.IsNullOrWhiteSpace(branch.Value!.Phone)
            && string.IsNullOrWhiteSpace(branch.Value.WhatsAppNumber))
        {
            var contact = await service.UpdateBranchAsync(branchId, new UpdateBranchRequest(
                branch.Value.Name, "+92 300 1234567", null, branch.Value.Email, branch.Value.Timezone));
            Assert.True(contact.IsSuccess, contact.Failure?.Message);
        }
        var b = branch.Value!;
        if (string.IsNullOrWhiteSpace(b.Address.Province) || string.IsNullOrWhiteSpace(b.Address.District)
            || string.IsNullOrWhiteSpace(b.Address.City) || string.IsNullOrWhiteSpace(b.Address.Street))
        {
            var address = await service.UpdateBranchAddressAsync(branchId, new UpdateBranchAddressRequest(
                new StoreBranchAddressDto("PK", "Punjab", "Lahore", "Lahore", null, "Main Street", null, null, null)));
            Assert.True(address.IsSuccess, address.Failure?.Message);
        }
        if (b.Latitude is null || b.Longitude is null)
        {
            var location = await service.UpdateBranchLocationAsync(
                branchId, new UpdateBranchLocationRequest(31.5204m, 74.3587m));
            Assert.True(location.IsSuccess, location.Failure?.Message);
        }
        var existingHours = await service.GetBranchHoursAsync(branchId);
        if (!existingHours.IsSuccess || existingHours.Value!.Weekly.All(d => d.Intervals.Count == 0))
        {
            var hours = await service.UpdateBranchHoursAsync(branchId, new UpdateBranchHoursRequest(
                new[]
                {
                    new BranchDayHoursDto(DayOfWeek.Wednesday,
                        new[] { new BranchHoursIntervalDto(new TimeOnly(9, 0), new TimeOnly(22, 0)) })
                }));
            Assert.True(hours.IsSuccess, hours.Failure?.Message);
        }
        if (!b.DineInEnabled && !b.TakeawayEnabled && !b.WhatsAppOrderingEnabled && !b.DeliveryEnabled)
        {
            var channels = await service.UpdateBranchChannelsAsync(
                branchId, new UpdateBranchChannelsRequest(false, true, false, false));
            Assert.True(channels.IsSuccess, channels.Failure?.Message);
        }
        else if (b.DeliveryEnabled && b.DeliveryAreaType != DeliveryAreaTypes.Polygon
                 && b.DeliveryRadiusKm is null)
        {
            var delivery = await service.UpdateBranchDeliverySettingsAsync(branchId,
                new UpdateBranchDeliverySettingsRequest(b.DeliveryFeeAmount, 5m, DeliveryAreaTypes.Radius, null));
            Assert.True(delivery.IsSuccess, delivery.Failure?.Message);
        }
    }

    /// <summary>Opens branch then store (the order the gate requires):
    /// completes the branch, opens it, ensures the store carries a contact
    /// number (preserving its other profile fields), then activates it.
    /// The store's business type must already be set by the caller.</summary>
    public static async Task OpenShopAsync(
        StoreService service, FakeSubscriptionEntitlementReader entitlements, Guid branchId)
    {
        await OpenBranchAsync(service, entitlements, branchId);
        var store = await service.GetCurrentStoreAsync();
        Assert.True(store.IsSuccess, store.Failure?.Message);
        if (string.IsNullOrWhiteSpace(store.Value!.Phone)
            && string.IsNullOrWhiteSpace(store.Value.WhatsAppNumber))
        {
            var profile = await service.UpdateProfileAsync(new UpdateStoreProfileRequest(
                store.Value.Name, store.Value.DescriptionShort, store.Value.DescriptionFull,
                "+92 300 1234567", store.Value.WhatsAppNumber, store.Value.Email,
                store.Value.WebsiteUrl, store.Value.DefaultCurrency, store.Value.DefaultLocale,
                store.Value.IsPublic, store.Value.BusinessType));
            Assert.True(profile.IsSuccess, profile.Failure?.Message);
        }
        var open = await service.ActivateAsync(new ChangeStoreStatusRequest());
        Assert.True(open.IsSuccess, open.Failure?.Message);
    }

    /// <summary>Completes then opens the branch; asserts both steps.</summary>
    public static async Task OpenBranchAsync(
        StoreService service, FakeSubscriptionEntitlementReader entitlements, Guid branchId)
    {
        await CompleteBranchAsync(service, entitlements, branchId);
        var open = await service.ActivateBranchAsync(branchId, new ChangeBranchStatusRequest());
        Assert.True(open.IsSuccess, open.Failure?.Message);
    }
}
