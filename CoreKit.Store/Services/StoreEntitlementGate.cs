using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using Microsoft.Extensions.Logging;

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
/// Logging (D-060, Theme G / QA-8): the logger follows the codebase's service
/// pattern — an optional constructor parameter (the SubscriptionService precedent),
/// so direct construction in tests keeps working with no logger and the host's DI
/// supplies the real one. Only FAIL-CLOSED anomaly denials are logged, once per
/// (tenant, key) at resolution time (never on a memoised cache hit): a reader
/// exception is an Error with the exception; an unwired reader, an unconfigured
/// key, a mis-typed DTO or a valueless DTO is a Warning naming the tenant, the
/// feature key and the reason class. A CONFIGURED answer — a boolean false, a
/// numeric zero — is a legitimate plan state, not an incident, and is not logged:
/// the resolver asks these questions on anonymous read paths, and a store whose
/// plan simply excludes a channel must not emit a warning per page view. No
/// entitlement values beyond the resolved limit shape, and nothing sensitive,
/// is ever logged.
/// </summary>
public sealed class StoreEntitlementGate
{
    private readonly ISubscriptionEntitlementReader? _reader;
    private readonly ILogger<StoreEntitlementGate>? _logger;

    // Request-scoped memoisation (see class remarks). A null cached DTO is a memoised
    // failure/unavailable answer: it still counts as the one permitted reader call for
    // the key in this scope and resolves fail-closed on every subsequent ask.
    private readonly Dictionary<(Guid TenantId, string FeatureKey), EffectiveEntitlementDto?> _cache = new();
    private readonly object _cacheLock = new();

    /// <param name="reader">Optional, exactly like the IStorePermissionChecker port:
    /// when the host has not wired Subscription's reader, every question fails closed.</param>
    /// <param name="logger">Optional (the SubscriptionService precedent): null in
    /// direct test construction, supplied by DI in the host.</param>
    public StoreEntitlementGate(ISubscriptionEntitlementReader? reader = null,
        ILogger<StoreEntitlementGate>? logger = null)
    {
        _reader = reader;
        _logger = logger;
    }

    /// <summary>Resolves the tenant's <see cref="StoreFeatureKeys.MaxBranches"/> limit.</summary>
    public async Task<StoreBranchLimit> GetBranchLimitAsync(Guid tenantId, CancellationToken ct = default)
    {
        var (dto, fresh) = await GetEntitlementAsync(tenantId, StoreFeatureKeys.MaxBranches, ct);
        var limit = MapNumericLimit(dto);
        if (fresh && !limit.IsUnlimited && limit.Limit == 0)
            LogFailClosedDenial(tenantId, StoreFeatureKeys.MaxBranches, NumericDenialReason(dto));
        return limit;
    }

    /// <summary>
    /// Answers a boolean feature question (the ST-07 channel checks) through the same
    /// sole call site: only an explicitly configured Boolean entitlement with value
    /// true grants the feature; every other shape denies, fail closed.
    /// </summary>
    public async Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        var (dto, fresh) = await GetEntitlementAsync(tenantId, featureKey, ct);
        var granted = dto is { Configured: true, Type: EntitlementType.Boolean, BooleanValue: true };
        if (fresh && !granted)
            LogFailClosedDenial(tenantId, featureKey, BooleanDenialReason(dto));
        return granted;
    }

    /// <summary>The fail-closed reason class for a numeric question, or null when the
    /// DTO is a configured answer (unlimited, a positive value, or an explicitly
    /// configured zero — plan state, not an anomaly).</summary>
    private string? NumericDenialReason(EffectiveEntitlementDto? dto)
    {
        if (dto is null) return _reader is null ? "reader-unwired" : "reader-unavailable";
        if (!dto.Configured) return "unconfigured";
        if (dto.Type != EntitlementType.Numeric) return "mis-typed";
        if (!dto.Unlimited && dto.NumericValue is null) return "no-value";
        return null;
    }

    /// <summary>The fail-closed reason class for a boolean question, or null when the
    /// DTO is a configured answer (an explicit true or false — plan state).</summary>
    private string? BooleanDenialReason(EffectiveEntitlementDto? dto)
    {
        if (dto is null) return _reader is null ? "reader-unwired" : "reader-unavailable";
        if (!dto.Configured) return "unconfigured";
        if (dto.Type != EntitlementType.Boolean) return "mis-typed";
        if (dto.BooleanValue is null) return "no-value";
        return null;
    }

    private void LogFailClosedDenial(Guid tenantId, string featureKey, string? reason)
    {
        if (reason is null) return;
        _logger?.LogWarning(
            "Store entitlement denied for tenant {TenantId}: feature {FeatureKey} resolved fail-closed ({Reason}); the feature is treated as not granted.",
            tenantId, featureKey, reason);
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
    private async Task<(EffectiveEntitlementDto? Dto, bool Fresh)> GetEntitlementAsync(Guid tenantId, string featureKey, CancellationToken ct)
    {
        var key = (tenantId, featureKey);
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var cached)) return (cached, false);
        }

        EffectiveEntitlementDto? dto = null;
        if (_reader is not null)
        {
            try
            {
                dto = await _reader.GetEntitlementAsync(tenantId, featureKey, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Fail closed: Subscription unavailable ⇒ no entitlement. The failure is
                // memoised like any other answer so the scope still performs exactly one
                // reader call per key (STR-NFR-003); the next request retries fresh.
                // The exception is logged once, here at the failure itself (D-060):
                // a Subscription outage silently denying every Store entitlement is
                // exactly the incident this log exists to surface.
                _logger?.LogError(ex,
                    "Subscription entitlement read failed for tenant {TenantId} and feature {FeatureKey}; failing closed.",
                    tenantId, featureKey);
                dto = null;
            }
        }

        lock (_cacheLock)
        {
            _cache[key] = dto;
        }
        return (dto, true);
    }
}
