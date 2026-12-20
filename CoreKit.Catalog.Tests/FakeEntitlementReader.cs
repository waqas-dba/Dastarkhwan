using CoreKit.Subscription.Contracts;

namespace CoreKit.Catalog.Tests;

/// <summary>
/// Entitlement reader double for Catalog tests (D-146F). Menu write operations
/// require the plan's store.digital_menu entitlement, fail closed; the default
/// here grants it (a tenant on a plan that includes the online menu — every
/// launch plan does), and <see cref="Granted"/> = false simulates the no-plan /
/// unpaid / expired tenant whose menu operations must be refused.
/// </summary>
public sealed class FakeEntitlementReader(bool granted = true) : ISubscriptionEntitlementReader
{
    public bool Granted { get; set; } = granted;

    /// <summary>Keys denied even while <see cref="Granted"/> (per-key
    /// gates such as catalog.deals, 2026-12-20).</summary>
    public HashSet<string> DeniedKeys { get; } = new(StringComparer.Ordinal);

    private bool Grants(string featureKey) => Granted && !DeniedKeys.Contains(featureKey);

    public Task<EffectiveEntitlementDto> GetEntitlementAsync(
        Guid tenantId, string featureKey, CancellationToken ct = default)
        => Task.FromResult(Grants(featureKey)
            ? new EffectiveEntitlementDto(featureKey, EntitlementType.Boolean,
                Configured: true, Unlimited: false, BooleanValue: true, NumericValue: null)
            : new EffectiveEntitlementDto(featureKey, EntitlementType.Boolean,
                Configured: false, Unlimited: false, BooleanValue: null, NumericValue: null));

    public Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => Task.FromResult(Grants(featureKey));

    public Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => Task.FromResult<decimal?>(null);

    public Task<bool> IsWithinLimitAsync(
        Guid tenantId, string featureKey, decimal currentUsage, CancellationToken ct = default)
        => Task.FromResult(Granted);

    public Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
        => Task.FromResult<SubscriptionStatus?>(Granted ? SubscriptionStatus.Active : null);
}
