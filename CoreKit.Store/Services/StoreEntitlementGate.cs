using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;

namespace CoreKit.Store.Services;

/// <summary>
/// The resolved branch limit for a tenant (ST-02, STR-INT-002): either
/// <see cref="IsUnlimited"/> (the plan grants branches without a count check) or a
/// concrete non-negative <see cref="Limit"/>. Zero is the fail-closed answer for every
/// "unknown" shape — unconfigured, mis-typed, valueless, reader missing or reader down.
/// </summary>
public readonly record struct StoreBranchLimit(bool IsUnlimited, int Limit)
{
    /// <summary>The fail-closed limit: no branches may be created.</summary>
    public static StoreBranchLimit None => new(false, 0);

    /// <summary>The unlimited grant: branch creation performs no count check.</summary>
    public static StoreBranchLimit Unlimited => new(true, 0);

    /// <summary>Whether one more branch may be created when <paramref name="currentCount"/>
    /// non-Closed branches already exist (the STR-FR-009 counting rule, applied by the
    /// ST-03/ST-04 creation path — this gate only resolves the limit).</summary>
    public bool AllowsCreation(int currentCount) => IsUnlimited || currentCount < Limit;
}

/// <summary>
/// ST-02 entitlement consumption (STR-INT-002, D-048 fencing rule): the SOLE call site
/// of <see cref="ISubscriptionEntitlementReader.GetEntitlementAsync"/> in Store code.
/// Every entitlement question Store ever asks — the numeric branch limit now, boolean
/// channel features for ST-07 later — goes through this adapter and that one method.
/// The reader's numeric-limit convenience method is never called from Store: its null
/// conflates "unconfigured" with "unlimited", while the DTO read here keeps
/// Configured / Unlimited / NumericValue explicit, which is what makes the fail-closed
/// mapping below possible. An architecture/source-scan pin in CoreKit.Store.Tests
/// asserts the banned method name never appears in CoreKit.Store sources.
///
/// Mapping (binding, STR-INT-002):
///   !Configured                                   ⇒ limit 0 / feature denied
///   non-Numeric type (for a numeric question)     ⇒ limit 0
///   Unlimited                                     ⇒ no count check
///   NumericValue v                                ⇒ max(0, floor(v))
///   Configured + !Unlimited + null NumericValue   ⇒ limit 0
///   boolean question                              ⇒ Configured AND Type Boolean AND BooleanValue true
///   null/unwired reader, or the reader throws     ⇒ limit 0 / feature denied, never throw
///
/// Memoisation (STR-NFR-003): each adapter instance caches the resolved DTO per
/// (tenant, feature key), so one scope performs exactly one reader call per key no
/// matter how often the answer is re-asked. The adapter is registered SCOPED, which
/// makes the field cache request-scoped memoisation — the only caching of entitlements
/// Store is permitted. There is deliberately no TTL and no static state: entitlement
/// freshness drives billing limits, so a stale copy must never outlive the request.
///
/// Atomicity note for consumers: the entitlement read CANNOT join Store's
/// transactions (Subscription answers from its own DbContext), so a limit resolution
/// is read-before-write and the limit + branch-count pair is NOT atomic. ST-03 branch
/// creation must re-check the count against the limit inside its advisory-lock
/// transaction; this gate only supplies the resolved limit.
///
/// Logging: Store has no logging precedent today (no ILogger anywhere in the module),
/// so reader failures fail closed silently here rather than inventing one; the denial
/// is observable to callers through the fail-closed result itself.
/// </summary>
public sealed class StoreEntitlementGate
{
    private readonly ISubscriptionEntitlementReader? _reader;

    // Request-scoped memoisation (see class remarks). A null cached DTO is a memoised
    // failure/unavailable answer: it still counts as the one permitted reader call for
    // the key in this scope and resolves fail-closed on every subsequent ask.
    private readonly Dictionary<(Guid TenantId, string FeatureKey), EffectiveEntitlementDto?> _cache = new();
    private readonly object _cacheLock = new();

    /// <param name="reader">Optional, exactly like the IStorePermissionChecker port:
    /// when the host has not wired Subscription's reader, every question fails closed.</param>
    public StoreEntitlementGate(ISubscriptionEntitlementReader? reader = null) => _reader = reader;

    /// <summary>Resolves the tenant's <see cref="StoreFeatureKeys.MaxBranches"/> limit.</summary>
    public async Task<StoreBranchLimit> GetBranchLimitAsync(Guid tenantId, CancellationToken ct = default)
    {
        var dto = await GetEntitlementAsync(tenantId, StoreFeatureKeys.MaxBranches, ct);
        return MapNumericLimit(dto);
    }

    /// <summary>
    /// Answers a boolean feature question (the ST-07 channel checks) through the same
    /// sole call site: only an explicitly configured Boolean entitlement with value
    /// true grants the feature; every other shape denies, fail closed.
    /// </summary>
    public async Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        var dto = await GetEntitlementAsync(tenantId, featureKey, ct);
        return dto is { Configured: true, Type: EntitlementType.Boolean, BooleanValue: true };
    }

    private static StoreBranchLimit MapNumericLimit(EffectiveEntitlementDto? dto)
    {
        if (dto is null || !dto.Configured) return StoreBranchLimit.None;
        if (dto.Type != EntitlementType.Numeric) return StoreBranchLimit.None;
        if (dto.Unlimited) return StoreBranchLimit.Unlimited;
        if (dto.NumericValue is not { } value) return StoreBranchLimit.None;
        var floored = Math.Floor(value);
        if (floored <= 0) return StoreBranchLimit.None;
        return floored >= int.MaxValue ? new StoreBranchLimit(false, int.MaxValue) : new StoreBranchLimit(false, (int)floored);
    }

    /// <summary>
    /// The one reader call site. Memoised per (tenant, key) for the lifetime of this
    /// scoped instance; a missing reader or a throwing reader resolves to null, which
    /// every mapping above treats as fail closed — Subscription being down must deny,
    /// never crash and never grant (spec test matrix, L-group).
    /// </summary>
    private async Task<EffectiveEntitlementDto?> GetEntitlementAsync(Guid tenantId, string featureKey, CancellationToken ct)
    {
        var key = (tenantId, featureKey);
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var cached)) return cached;
        }

        EffectiveEntitlementDto? dto = null;
        if (_reader is not null)
        {
            try
            {
                dto = await _reader.GetEntitlementAsync(tenantId, featureKey, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Fail closed: Subscription unavailable ⇒ no entitlement. The failure is
                // memoised like any other answer so the scope still performs exactly one
                // reader call per key (STR-NFR-003); the next request retries fresh.
                dto = null;
            }
        }

        lock (_cacheLock)
        {
            _cache[key] = dto;
        }
        return dto;
    }
}
