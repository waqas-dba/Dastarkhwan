using CoreKit.Subscription.Contracts;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// J-07 publish-completeness fixture support (fix cycle 1): publishing
/// requires an explicit value for every registry entitlement key and
/// there is no acknowledgement bypass, so HTTP fixtures that publish a
/// plan state complete values. Stated values win; every unstated
/// registry key gets its explicit fail-closed value (off / 0). Feature
/// rows are seeded by <see cref="WebHttpFixture.SeedRegistryFeaturesAsync"/>
/// (direct seed, like the fixture's branch row — creating thirteen
/// features over HTTP would burn the platform write rate limit).
/// </summary>
internal static class PlanFixtureHttp
{
    public static object[] Complete(
        params (string Key, bool? BooleanValue, decimal? NumericValue)[] stated)
    {
        var byKey = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (key, booleanValue, numericValue) in stated)
            byKey[key] = new
            {
                featureKey = key,
                booleanValue,
                numericValue,
                unlimited = false,
            };
        foreach (var key in KnownEntitlementKeys.All)
            byKey.TryAdd(key.Key, new
            {
                featureKey = key.Key,
                booleanValue = key.Type == EntitlementType.Boolean ? false : (bool?)null,
                numericValue = key.Type == EntitlementType.Numeric ? 0m : (decimal?)null,
                unlimited = false,
            });
        return byKey.Values.ToArray();
    }
}
