using CoreKit.Store.Contracts;
using CoreKit.Subscription.Contracts;
using Microsoft.Extensions.Caching.Memory;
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

    /// <summary>Whether one more branch may be created when <paramref name="currentCount"/> non-Closed branches already exist (the STR-FR-009 counting rule, applied by the ST-03/ST-04 creation path — this gate only resolves the limit).</summary>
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
/// Memoisation (STR-NFR-003): resolved DTOs are cached per (tenant, feature key)
/// through <see cref="IMemoryCache"/>, so repeated requests for the same key within
/// the TTL perform exactly one reader call no matter how often the answer is re-asked.
/// The adapter is registered SCOPED, but its cache is the cross-request
/// <see cref="IMemoryCache"/> (registered as a singleton by the host), so entitlement
/// lookups are shared across requests — not re-fetched per scope.
///
/// Freshness (D-101, closing DATA-03): the cache key also carries the entitlement
/// generation pair from <see cref="EntitlementGenerationTracker"/> — a per-tenant
/// generation and a global one — captured BEFORE the reader runs and stamped on
/// the stored entry. Subscription bumps a tenant's generation after every
/// committed mutation of that tenant's entitlement (and the global generation
/// when the feature catalogue changes), so the very next read after a plan,
/// override or suspend change misses the stale entry and re-resolves: freshness
/// comes from the generations, not from the clock. The 60-second absolute
/// expiration is demoted to a backstop — a memory bound and the freshness floor
/// for the unwired-tracker composition, where generations never move and the
/// behaviour is exactly the pre-D-101 TTL-only one. Capturing the pair before
/// the read closes the in-flight race: a bump landing mid-read moves the current
/// pair on, so the in-flight answer is stored under the pair it started in and
/// is never served after the bump. Failures (reader unwired, unavailable, or
/// throwing) are NOT cached — the next request retries fresh so a transient
/// Subscription outage does not deny features for the full TTL.
///
/// Revocation bound (MVP-04): a cached answer NEVER outlives the
/// subscription's own time bound — the reader stamps ValidUntilUtc
/// (period/grace/trial end or scheduled cancellation) and the cache
/// entry expires at min(TTL, ValidUntilUtc), so time-based expiry
/// revokes on the first read at/after the bound, not up to a TTL
/// later. The TTL itself is 60 seconds: it is only the cross-instance
/// backstop (the generation tracker is in-process; the deployment is
/// single-instance), bounding a mutation made on another instance to
/// at most 60 seconds of stale grant. Same-instance mutations revoke
/// immediately via the generation bump, as before.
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
public sealed class StoreEntitlementGate : IStoreEmployeeLimitReader
{
    private readonly ISubscriptionEntitlementReader? _reader;
    private readonly IMemoryCache? _cache;
    // Per-instance fallback memoisation used when IMemoryCache is not supplied
    // (e.g. direct test construction). Provides within-scope caching so one
    // gate instance performs exactly one reader call per key (STR-NFR-003).
    // Keyed exactly like the IMemoryCache path — tenant, feature key, and the
    // D-101 generation pair — so both memoisation layers honour the same
    // freshness rule.
    private readonly Dictionary<(Guid TenantId, string FeatureKey, long TenantGeneration, long GlobalGeneration), (EffectiveEntitlementDto Dto, DateTime ExpiresAtUtc)> _localCache = new();
    private readonly TimeProvider _time;

    /// <summary>MVP-04 cross-instance backstop TTL (see class remarks).</summary>
    internal static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    /// <summary>MVP-04: how long an answer may be cached — the TTL,
    /// shortened to the subscription's own ValidUntilUtc bound. Zero or
    /// negative means do not cache (already at/past the bound).</summary>
    internal static TimeSpan CacheLifetimeFor(EffectiveEntitlementDto dto, DateTime nowUtc)
    {
        if (dto.ValidUntilUtc is not { } validUntil) return CacheTtl;
        var untilBound = validUntil - nowUtc;
        return untilBound < CacheTtl ? untilBound : CacheTtl;
    }
    private readonly ILogger<StoreEntitlementGate>? _logger;
    private readonly EntitlementGenerationTracker? _generations;

    /// <param name="reader">Optional, exactly like the IStorePermissionChecker port:
    /// when the host has not wired Subscription's reader, every question fails closed.</param>
    /// <param name="cache">IMemoryCache for cross-request caching of entitlement
    /// lookups. Provides true cross-request caching with absolute expiration, so
    /// repeated requests for the same (tenant, feature) within the TTL do not hit
    /// the Subscription database again.</param>
    /// <param name="logger">Optional (the SubscriptionService precedent): null in
    /// direct test construction, supplied by DI in the host.</param>
    /// <param name="generations">Optional (D-101), the gate's existing optional-port
    /// pattern: when the host has not wired the generation tracker, generations
    /// read as a constant (0, 0) and freshness is the TTL alone — the pre-D-101
    /// behaviour — rather than a composition failure.</param>
    public StoreEntitlementGate(ISubscriptionEntitlementReader? reader = null,
        IMemoryCache? cache = null,
        ILogger<StoreEntitlementGate>? logger = null,
        EntitlementGenerationTracker? generations = null,
        TimeProvider? time = null)
    {
        _reader = reader;
        _cache = cache;
        _logger = logger;
        _generations = generations;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Q-11 plan leg for the owner status verdict: true = no entitled
    /// plan, false = entitled, null = could not be read (reader unwired
    /// or unavailable; unknown, never assumed). Resolved through the
    /// one fenced reader call (STR-INT-002: GetEntitlementAsync only)
    /// on <see cref="StoreFeatureKeys.MaxBranches"/>: the reader answers
    /// a not-entitled tenant with the unconfigured shape carrying
    /// BooleanValue=false, while an entitled tenant whose plan simply
    /// does not configure the key gets the feature's own type with a
    /// null BooleanValue; that shape difference is the entitled signal.
    /// No billing facts leave this method.
    /// </summary>
    public async Task<bool?> GetPlanPausedAsync(Guid tenantId, CancellationToken ct = default)
    {
        var (dto, _) = await GetEntitlementAsync(tenantId, StoreFeatureKeys.MaxBranches, ct);
        if (dto is null) return null;
        return !dto.Configured && dto.BooleanValue == false;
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

    /// <summary>D-154: resolves store.max_employees_per_branch with the
    /// same fail-closed mapping as the branch limit, keeping configured
    /// distinct from unconfigured for the usage projection.</summary>
    public async Task<StoreEmployeeLimitDto> GetEmployeeLimitAsync(Guid tenantId, CancellationToken ct = default)
    {
        var (dto, fresh) = await GetEntitlementAsync(tenantId, StoreFeatureKeys.MaxEmployeesPerBranch, ct);
        var limit = MapNumericLimit(dto);
        if (fresh && !limit.IsUnlimited && limit.Limit == 0)
            LogFailClosedDenial(tenantId, StoreFeatureKeys.MaxEmployeesPerBranch, NumericDenialReason(dto));
        var configured = dto is { Configured: true, Type: EntitlementType.Numeric }
            && (dto.Unlimited || dto.NumericValue is not null);
        return new StoreEmployeeLimitDto(configured, limit.IsUnlimited, limit.Limit);
    }

    /// <summary>
    /// Answers a boolean feature question (the ST-07 channel checks) through the same
    /// sole call site: only an explicitly configured Boolean entitlement with value
    /// true grants the feature; every other shape denies, fail closed.
    /// </summary>
    public async Task<bool> HasFeatureAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
        => await HasFeatureStateAsync(tenantId, featureKey, ct) == true;

    /// <summary>Tri-state boolean feature answer (store customization
    /// Phase 0, 2026-12-21): true = granted, false = read and not
    /// granted, null = the plan could not be read (reader unwired or
    /// unavailable). Callers that REPORT a reason to the owner (custom
    /// domain serving truth) must not claim "not in your plan" when
    /// the truth is "could not check"; enforcement callers keep using
    /// <see cref="HasFeatureAsync"/>, which fails closed on null.</summary>
    public async Task<bool?> HasFeatureStateAsync(Guid tenantId, string featureKey, CancellationToken ct = default)
    {
        var (dto, fresh) = await GetEntitlementAsync(tenantId, featureKey, ct);
        if (dto is null)
        {
            if (fresh) LogFailClosedDenial(tenantId, featureKey, BooleanDenialReason(dto));
            return null;
        }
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
    /// The one reader call site. Resolved via <see cref="IMemoryCache"/> for
    /// cross-request caching with absolute expiration, so repeated requests for the
    /// same (tenant, feature) within the TTL do not hit the Subscription database again.
    /// A missing reader or a throwing reader resolves to null, which every mapping above
    /// treats as fail closed — Subscription being down must deny, never crash and never
    /// grant (spec test matrix, L-group).
    /// </summary>
    private async Task<(EffectiveEntitlementDto? Dto, bool Fresh)> GetEntitlementAsync(Guid tenantId, string featureKey, CancellationToken ct)
    {
        // D-101: capture the generation pair BEFORE the reader runs; the pair is
        // part of the key for both the lookup and the store below. A change
        // notification landing while the read is in flight moves the current
        // pair on, so this resolution is stored under the pair it started in —
        // already unreachable by the time it lands — and the next read
        // re-resolves against the committed change. Absent tracker = a constant
        // (0, 0) pair = the pre-D-101 key shape and TTL-only freshness.
        var (tenantGeneration, globalGeneration) = _generations?.Current(tenantId) ?? (0L, 0L);
        var key = (tenantId, featureKey, tenantGeneration, globalGeneration);

        // Check the cross-request cache first — cache hits return immediately without touching the reader.
        if (_cache is not null && _cache.TryGetValue(key, out var cached))
            return (cached as EffectiveEntitlementDto, false);

        // Fallback to the per-instance local cache when IMemoryCache is not supplied
        // (direct test construction). Provides within-scope memoisation so one gate
        // instance performs exactly one reader call per key (STR-NFR-003).
        if (_cache is null && _localCache.TryGetValue(key, out var localCached)
            && localCached.ExpiresAtUtc > _time.GetUtcNow().UtcDateTime)
            return (localCached.Dto, false);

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
                // NOT cached (STR-NFR-003): the next request retries fresh so a
                // transient Subscription outage does not deny features for the full
                // TTL. The exception is logged once, here at the failure itself (D-060):
                // a Subscription outage silently denying every Store entitlement is
                // exactly the incident this log exists to surface.
                _logger?.LogError(ex,
                    "Subscription entitlement read failed for tenant {TenantId} and feature {FeatureKey}; failing closed.",
                    tenantId, featureKey);
                dto = null;
            }
        }

        // Store only successful (non-null) resolutions. Failures — reader unwired,
        // reader unavailable, or reader threw — are NOT cached: the next request
        // retries fresh so a transient Subscription outage does not deny features
        // for the full cache TTL. A configured answer (Configured:false, zero limit,
        // etc.) is legitimate plan state, not a failure, and is cached as usual.
        if (dto is not null)
        {
            // MVP-04: never cache past the subscription's time bound.
            var nowUtc = _time.GetUtcNow().UtcDateTime;
            var lifetime = CacheLifetimeFor(dto, nowUtc);
            if (lifetime > TimeSpan.Zero)
            {
                if (_cache is not null)
                    _cache.Set(key, dto, lifetime);
                else
                    _localCache[key] = (dto, nowUtc + lifetime);
            }
        }

        return (dto, true);
    }
}