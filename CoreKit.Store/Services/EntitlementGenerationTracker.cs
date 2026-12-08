using System.Collections.Concurrent;
using CoreKit.Subscription.Contracts;

namespace CoreKit.Store.Services;

/// <summary>
/// D-101: the generation counters the Store entitlement gate folds into its cache
/// keys — the AccessCache pattern (CoreKit.Access) applied to entitlement answers.
/// A per-tenant generation and one global generation, both monotonically
/// increasing; the gate stamps every cached DTO with the pair current when its
/// resolution began, so a bump makes every entry stamped with an older pair
/// unreachable without enumerating or evicting anything.
///
/// This class is also the composition's <see cref="IEntitlementChangeNotifier"/>:
/// Subscription calls it after a mutation commits — a tenant-scoped change bumps
/// only that tenant's generation (other tenants keep their cached answers), and
/// a feature-catalogue change bumps the global generation because a feature's
/// scope is platform-wide. Registered as a SINGLETON: the counters are the
/// shared freshness state for every scoped gate instance and every scoped
/// SubscriptionService in the process. Deployment is a single web host (the
/// lifecycle worker runs in-process), so in-process counters are sufficient;
/// were the web tier ever scaled out, the generations would move to a database
/// version stamp read per resolution — the recorded D-101 upgrade path.
///
/// Non-throwing by construction (the notifier contract): the tenant bump is a
/// single atomic dictionary update and the global bump a single interlocked
/// increment; neither allocates a result, blocks, or touches I/O. Generation
/// metadata lives here, outside IMemoryCache, so it never expires with the
/// entries it stamps (the AccessCache discipline).
/// </summary>
public sealed class EntitlementGenerationTracker : IEntitlementChangeNotifier
{
    private readonly ConcurrentDictionary<Guid, long> _tenantGenerations = new();
    private long _globalGeneration;

    /// <summary>The generation pair a resolution for <paramref name="tenantId"/>
    /// starts under: the tenant's own generation and the global (feature-scope)
    /// generation. A tenant never signalled reads as generation 0.</summary>
    public (long TenantGeneration, long GlobalGeneration) Current(Guid tenantId)
        => (_tenantGenerations.TryGetValue(tenantId, out var tenantGeneration) ? tenantGeneration : 0L,
            Interlocked.Read(ref _globalGeneration));

    /// <inheritdoc/>
    public void NotifyTenantEntitlementChanged(Guid tenantId)
        => _tenantGenerations.AddOrUpdate(tenantId, 1L, static (_, current) => current + 1);

    /// <inheritdoc/>
    public void NotifyFeatureEntitlementChanged(string featureKey)
        => Interlocked.Increment(ref _globalGeneration);
}
