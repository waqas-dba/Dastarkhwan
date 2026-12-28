using CoreKit.Subscription.Contracts;
using CoreKit.Subscription.Services;

namespace CoreKit.Subscription.Tests.Support;

/// <summary>
/// J-07 publish-completeness fixture support (fix cycle 1): publishing
/// requires an explicit value for every registry entitlement key and
/// there is no acknowledgement bypass, so fixtures that publish a plan
/// as setup state complete values instead. Stated values win; every
/// unstated registry key gets its explicit fail-closed value (off for
/// a Boolean, 0 for a count) — the same behaviour the absent key had,
/// now stated. Draft-only fixtures keep their partial sets: only
/// publish-intended plans are completed.
/// </summary>
internal static class PlanFixture
{
    public static IReadOnlyList<EntitlementInput> Complete(
        IEnumerable<EntitlementInput>? stated = null)
    {
        var byKey = new Dictionary<string, EntitlementInput>(StringComparer.Ordinal);
        foreach (var input in stated ?? Array.Empty<EntitlementInput>())
            byKey[input.FeatureKey.Trim().ToLowerInvariant()] = input;
        foreach (var key in KnownEntitlementKeys.All)
            byKey.TryAdd(key.Key, key.Type == EntitlementType.Boolean
                ? new EntitlementInput(key.Key, false)
                : new EntitlementInput(key.Key, NumericValue: 0));
        return byKey.Values.ToArray();
    }

    /// <summary>Creates every registry feature that does not exist yet
    /// (a plan's complete entitlement set must reference active
    /// features). Existing features — including a mandatory one a test
    /// created first — are left exactly as they are.</summary>
    public static async Task EnsureRegistryFeaturesAsync(SubscriptionService service)
    {
        foreach (var key in KnownEntitlementKeys.All)
            await service.CreateFeatureAsync(new CreateFeatureRequest(
                new FeatureInput(key.Key, key.Name, null, key.Type, key.Unit,
                    UnlimitedAllowed: key.UnlimitedAllowed)));
    }
}
