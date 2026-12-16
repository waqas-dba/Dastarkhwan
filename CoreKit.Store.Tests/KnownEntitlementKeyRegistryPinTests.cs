using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// StoreFeatureKeys is the literal mirror Store code reads entitlements
/// through (Store.Contracts references no other project by architecture
/// rule); KnownEntitlementKeys in Subscription.Contracts is the registry
/// feature creation validates against. This pin fails the build's test
/// run if the two ever drift — a key Store reads but the registry does
/// not know could not be created correctly, and a registry key Store
/// never reads would promise customers a feature that does nothing.
/// </summary>
public sealed class KnownEntitlementKeyRegistryPinTests
{
    [Fact]
    public void Store_feature_keys_match_the_known_entitlement_registry_exactly()
    {
        var storeKeys = new[]
        {
            StoreFeatureKeys.MaxBranches, StoreFeatureKeys.DineIn, StoreFeatureKeys.Takeaway,
            StoreFeatureKeys.WhatsAppOrdering, StoreFeatureKeys.Delivery,
            StoreFeatureKeys.DigitalMenu, StoreFeatureKeys.StorefrontCustomization,
            StoreFeatureKeys.CustomDomain, StoreFeatureKeys.MaxEmployeesPerBranch,
            StoreFeatureKeys.MaxDeliveryZonesPerBranch
        };
        Assert.Equal(
            storeKeys.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            KnownEntitlementKeys.All.Select(x => x.Key).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Equal(KnownEntitlementKeys.StoreMaxBranches, StoreFeatureKeys.MaxBranches);
        Assert.Equal(EntitlementType.Numeric,
            KnownEntitlementKeys.All.Single(x => x.Key == StoreFeatureKeys.MaxBranches).Type);
        Assert.Equal(KnownEntitlementKeys.StoreMaxEmployeesPerBranch, StoreFeatureKeys.MaxEmployeesPerBranch);
        Assert.Equal(EntitlementType.Numeric,
            KnownEntitlementKeys.All.Single(x => x.Key == StoreFeatureKeys.MaxEmployeesPerBranch).Type);
        Assert.Equal(KnownEntitlementKeys.DeliveryMaxZonesPerBranch, StoreFeatureKeys.MaxDeliveryZonesPerBranch);
        Assert.Equal(EntitlementType.Numeric,
            KnownEntitlementKeys.All.Single(x => x.Key == StoreFeatureKeys.MaxDeliveryZonesPerBranch).Type);
    }
}
