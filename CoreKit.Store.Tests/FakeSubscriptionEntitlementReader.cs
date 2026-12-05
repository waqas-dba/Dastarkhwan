using CoreKit.Subscription.Contracts;

namespace CoreKit.Store.Tests;

/// <summary>
/// Scriptable test double for Subscription's entitlement reader (ST-02, spec §G):
/// per-key DTOs for the Configured-with-value / Unlimited / unconfigured / mis-typed /
/// null-value shapes, a throw mode simulating Subscription being down, and call
/// counting so memoisation tests can prove exactly one reader call per key per scope.
/// Unscripted keys answer unconfigured — the fail-closed default a real plan without
/// the feature produces. The reader's other members throw: Store is fenced to
/// GetEntitlementAsync only (STR-INT-002), so a call to any of them is a test failure
/// by construction, not a silent wrong answer.
/// </summary>
public sealed class FakeSubscriptionEntitlementReader : ISubscriptionEntitlementReader
{
    private readonly Dictionary<string, EffectiveEntitlementDto> _scripted = new(StringComparer.Ordinal);

    /// <summary>When true, GetEntitlementAsync throws — Subscription is down.</summary>
    public bool ThrowOnRead { get; set; }

    /// <summary>How many times GetEntitlementAsync was called.</summary>
    public int GetEntitlementCallCount { get; private set; }

    /// <summary>Every (tenant, key) asked, in call order.</summary>
    public List<(Guid TenantId, string FeatureKey)> Calls { get; } = new();

    /// <summary>Scripts the exact DTO returned for the DTO's feature key.</summary>
    public FakeSubscriptionEntitlementReader Script(EffectiveEntitlementDto dto)
    {
        _scripted[dto.FeatureKey] = dto;
        return this;
    }

    /// <summary>Scripts a Numeric entitlement for <paramref name="featureKey"/>.</summary>
    public FakeSubscriptionEntitlementReader ScriptNumeric(string featureKey, decimal? value,
        bool configured = true, bool unlimited = false)
        => Script(new EffectiveEntitlementDto(featureKey, EntitlementType.Numeric, configured, unlimited, null, value));

    /// <summary>Scripts a Boolean entitlement for <paramref name="featureKey"/>.</summary>
    public FakeSubscriptionEntitlementReader ScriptBoolean(string featureKey, bool? value, bool configured = true)
        => Script(new EffectiveEntitlementDto(featureKey, EntitlementType.Boolean, configured, false, value, null));

    public Task<EffectiveEntitlementDto> GetEntitlementAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        GetEntitlementCallCount++;
        Calls.Add((tenantId, featureKey));
        if (ThrowOnRead)
            throw new InvalidOperationException("Fake Subscription outage (ThrowOnRead).");
        return Task.FromResult(_scripted.TryGetValue(featureKey, out var dto)
            ? dto
            : new EffectiveEntitlementDto(featureKey, EntitlementType.Numeric, Configured: false, Unlimited: false, null, null));
    }

    public Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => throw new NotSupportedException("Store must resolve features through GetEntitlementAsync only (STR-INT-002).");

    public Task<decimal?> GetNumericLimitAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => throw new NotSupportedException("Banned in Store code (STR-INT-002 / D-048): its null conflates unconfigured with unlimited.");

    public Task<bool> IsWithinLimitAsync(Guid tenantId, string featureKey, decimal currentUsage, CancellationToken ct = default)
        => throw new NotSupportedException("Store must resolve limits through GetEntitlementAsync only (STR-INT-002).");

    public Task<SubscriptionStatus?> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
        => throw new NotSupportedException("Store must resolve entitlements through GetEntitlementAsync only (STR-INT-002).");
}
