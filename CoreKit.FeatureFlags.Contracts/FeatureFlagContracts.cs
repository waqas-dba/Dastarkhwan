namespace CoreKit.FeatureFlags.Contracts;

/// <summary>
/// Feature Flags module contracts (VER-02, owner approval 2026-12-20).
/// This project references nothing.
///
/// A feature flag is a RELEASE gate, orthogonal to the other two gates:
/// effective access = flag enabled (released) AND entitlement granted
/// (purchased, Subscription) AND permission held (employee, Access).
/// A flag never grants an entitlement and an entitlement never bypasses
/// a kill switch. Flags must never gate authentication, RLS, payment
/// integrity or data deletion — the owning-module allowlist in the
/// service excludes the Identity/Access/Tenant security surfaces.
///
/// Targeting is deliberately the smallest useful set: global lifecycle,
/// environment allowlist, per-tenant Allow/Block overrides and
/// internal/preview tenants. There is NO percentage rollout (deferred
/// until tenant count makes cohorts meaningful), no branch-level and
/// no user-level flags.
/// </summary>
public static class FeatureFlagPermissionNames
{
    /// <summary>Platform-only flag management (create/edit/kill switch/
    /// tenant overrides/audit read). Declared in Integration as
    /// PlatformOnly, granted only through the platform-administrator
    /// template — the platform.support.read declaration shape.</summary>
    public const string Manage = "platform.feature_flags.manage";

    /// <summary>Existing read-only platform permission, reused for the
    /// module inventory read (VER-03).</summary>
    public const string SupportRead = "platform.support.read";
}

/// <summary>Flag lifecycle. Proposed/InDevelopment never evaluate on;
/// Preview is internal/test tenants only; Released (and Deprecated,
/// which still works while it is being removed) follow DefaultEnabled;
/// Disabled and Retired are hard off. The kill switch is a separate
/// boolean so an emergency stop never rewrites the lifecycle state the
/// flag returns to when the switch is released.</summary>
public enum FeatureFlagLifecycle
{
    Proposed = 0,
    InDevelopment = 1,
    Preview = 2,
    Released = 3,
    Disabled = 4,
    Deprecated = 5,
    Retired = 6,
}

/// <summary>Per-tenant override. Block wins over everything except the
/// unknown/kill/environment legs above it. Allow is a pilot mechanism
/// available only from Preview onward; it cannot expose planned or
/// in-development functionality. No override = lifecycle default.</summary>
public enum TenantOverrideState
{
    Allow = 0,
    Block = 1,
}

/// <summary>One flag definition as platform administration sees it.
/// Environments is the environment allowlist (exact host environment
/// names, case-insensitive; "*" allows every environment). An empty
/// allowlist allows NO environment — fail closed, never "all".</summary>
public sealed record FeatureFlagDto(
    string Key,
    string Name,
    string? Description,
    string OwningModule,
    FeatureFlagLifecycle Lifecycle,
    bool DefaultEnabled,
    IReadOnlyList<string> Environments,
    bool KillSwitch,
    string? EntitlementKeyDependency,
    string? IntroducedInRelease,
    int ConfigRevision,
    DateTime CreatedAtUtc,
    DateTime? UpdatedAtUtc,
    IReadOnlyList<FeatureFlagTenantOverrideDto> Overrides,
    IReadOnlyList<string>? SupportedEnvironments = null,
    bool IsRegistered = true,
    int OverrideCount = 0,
    int AllowOverrideCount = 0,
    int BlockOverrideCount = 0);

public sealed record FeatureFlagTenantOverridePageDto(
    int Page,
    int PageSize,
    int Total,
    IReadOnlyList<FeatureFlagTenantOverrideDto> Items);

public sealed record FeatureFlagTenantOverrideDto(
    Guid TenantId,
    TenantOverrideState State,
    string? Reason,
    Guid? ChangedBy,
    DateTime ChangedAtUtc);

/// <summary>Create a flag. Key is dotted lowercase (e.g.
/// "reports.advanced") and immutable afterwards. New flags should be
/// created Proposed/InDevelopment/Preview with DefaultEnabled false —
/// deploy dark, enable progressively.</summary>
public sealed record CreateFeatureFlagRequest(
    string Key,
    string Name,
    string? Description,
    string OwningModule,
    FeatureFlagLifecycle Lifecycle,
    bool DefaultEnabled,
    IReadOnlyList<string> Environments,
    string? EntitlementKeyDependency = null,
    string? IntroducedInRelease = null,
    string? Reason = null);

/// <summary>Full replace of a flag's mutable facts (key and owning
/// module are identity and absent). KillSwitch is the emergency stop:
/// evaluated before every targeting leg. Reason is recorded in the
/// audit row; it is required when the kill switch is engaged.</summary>
public sealed record UpdateFeatureFlagRequest(
    string Name,
    string? Description,
    FeatureFlagLifecycle Lifecycle,
    bool DefaultEnabled,
    IReadOnlyList<string> Environments,
    bool KillSwitch,
    string? EntitlementKeyDependency = null,
    string? IntroducedInRelease = null,
    string? Reason = null);

/// <summary>Set (create or replace) one tenant's override.</summary>
public sealed record SetTenantOverrideRequest(
    TenantOverrideState State,
    string? Reason = null);

/// <summary>One append-only audit row. Before/After are JSON snapshots
/// of the flag (or override) around the change; null Before = created,
/// null After = removed.</summary>
public sealed record FeatureFlagAuditDto(
    Guid Id,
    string FeatureKey,
    string Operation,
    Guid? TenantId,
    Guid? ActorId,
    string? Reason,
    string? BeforeJson,
    string? AfterJson,
    DateTime OccurredAtUtc);

/// <summary>The evaluated flag set for one tenant in this environment:
/// every DEFINED flag key mapped to its verdict (unknown keys are not
/// listed — clients treat absence as disabled, the fail-closed rule).
/// Presentation only on the client; the server re-evaluates at every
/// gated operation.</summary>
public sealed record EvaluatedFeatureFlagsDto(
    Guid TenantId,
    string Environment,
    long Generation,
    IReadOnlyDictionary<string, bool> Flags);

public sealed record FeatureFlagFieldError(string Field, string Message);

public sealed record FeatureFlagFailure(string Code, string Message, int HttpStatus,
    IReadOnlyList<FeatureFlagFieldError>? FieldErrors = null);

public sealed class FeatureFlagResult<T>
{
    private FeatureFlagResult(T? value, FeatureFlagFailure? failure) { Value = value; Failure = failure; }
    public bool IsSuccess => Failure is null;
    public T? Value { get; }
    public FeatureFlagFailure? Failure { get; }
    public static FeatureFlagResult<T> Success(T value) => new(value, null);
    public static FeatureFlagResult<T> Fail(string code, string message, int httpStatus = 400)
        => new(default, new FeatureFlagFailure(code, message, httpStatus));
    public static FeatureFlagResult<T> Fail(string code, string message, int httpStatus,
        IReadOnlyList<FeatureFlagFieldError> fieldErrors)
        => new(default, new FeatureFlagFailure(code, message, httpStatus, fieldErrors));
}

/// <summary>The immutable definition snapshot evaluation runs over —
/// the cache's unit. Kept in Contracts so the precedence below has
/// exactly one implementation every consumer shares.</summary>
public sealed record FeatureFlagDefinition(
    string Key,
    FeatureFlagLifecycle Lifecycle,
    bool DefaultEnabled,
    IReadOnlyList<string> Environments,
    bool KillSwitch);

/// <summary>Code-owned metadata for an implemented application feature.
/// The registry is authoritative; platform administration configures
/// operational availability but never creates or renames these facts.</summary>
public sealed record RegisteredFeatureFlag(
    string Key,
    string Name,
    string? Description,
    string OwningModule,
    string? EntitlementKeyDependency,
    IReadOnlyList<string> SupportedEnvironments,
    string IntroducedInRelease,
    string? RetiredInRelease = null);

/// <summary>Current supported flag definitions. Add entries only alongside
/// implemented, server-enforced feature gates. Empty until such a feature
/// is approved; do not mirror subscription entitlements as flags.</summary>
public static class KnownFeatureFlags
{
    public static IReadOnlyList<RegisteredFeatureFlag> All { get; } = Array.Empty<RegisteredFeatureFlag>();

    private static readonly IReadOnlyDictionary<string, RegisteredFeatureFlag> ByKey =
        All.ToDictionary(x => x.Key, StringComparer.Ordinal);

    public static bool TryGet(string? key, out RegisteredFeatureFlag definition)
    {
        definition = null!;
        return key is not null && ByKey.TryGetValue(key.Trim().ToLowerInvariant(), out definition!);
    }
}

public interface IFeatureFlagRegistry
{
    IReadOnlyList<RegisteredFeatureFlag> All { get; }
    bool TryGet(string? key, out RegisteredFeatureFlag definition);
}

/// <summary>Production registry adapter. The collection is compiled into
/// the application and starts empty until an implemented feature is added.</summary>
public sealed class ApplicationFeatureFlagRegistry : IFeatureFlagRegistry
{
    public IReadOnlyList<RegisteredFeatureFlag> All => KnownFeatureFlags.All;
    public bool TryGet(string? key, out RegisteredFeatureFlag definition)
        => KnownFeatureFlags.TryGet(key, out definition);
}

/// <summary>
/// THE evaluation precedence (VER-02, exact — do not reorder):
/// 1. Unknown key → disabled (fail closed).
/// 2. Kill switch, or Lifecycle Disabled/Retired → disabled.
/// 3. Environment not in the allowlist → disabled.
/// 4. Tenant override Block → disabled.
/// 5. Tenant override Allow → enabled only at Preview/Released/Deprecated.
/// 6. Released/Deprecated → DefaultEnabled; Preview → internal/test
///    tenants only; Proposed/InDevelopment → disabled.
/// </summary>
public static class FeatureFlagEvaluator
{
    public static bool Evaluate(
        FeatureFlagDefinition? definition,
        TenantOverrideState? tenantOverride,
        string environment,
        bool isInternalTenant)
    {
        // 1. Unknown key: fail closed.
        if (definition is null) return false;
        // 2. Kill switch / hard-off lifecycle overrides all targeting.
        if (definition.KillSwitch
            || definition.Lifecycle is FeatureFlagLifecycle.Disabled
                or FeatureFlagLifecycle.Retired)
            return false;
        // 3. Environment allowlist (empty allows nothing).
        if (!definition.Environments.Any(env =>
                string.Equals(env, "*", StringComparison.Ordinal)
                || string.Equals(env, environment, StringComparison.OrdinalIgnoreCase)))
            return false;
        // 4/5. Tenant override: Block before Allow is structural —
        // a tenant holds at most one override row.
        if (tenantOverride == TenantOverrideState.Block) return false;
        if (tenantOverride == TenantOverrideState.Allow)
            return definition.Lifecycle is FeatureFlagLifecycle.Preview
                or FeatureFlagLifecycle.Released
                or FeatureFlagLifecycle.Deprecated;
        // 6. Lifecycle default.
        return definition.Lifecycle switch
        {
            FeatureFlagLifecycle.Released => definition.DefaultEnabled,
            // Deprecated still works while being removed; Retired is off.
            FeatureFlagLifecycle.Deprecated => definition.DefaultEnabled,
            FeatureFlagLifecycle.Preview => isInternalTenant,
            _ => false,
        };
    }
}

/// <summary>Platform permission port, implemented in Integration over
/// Access's IPermissionChecker. Fail closed: no checker, no user or no
/// permission all mean false. Tenants have no write path at all — the
/// management surface is platform-auth only.</summary>
public interface IFeatureFlagPermissionChecker
{
    Task<bool> HasPlatformPermissionAsync(string permission, CancellationToken ct = default);
}

/// <summary>Platform management + tenant evaluated read. Every write is
/// audited append-only and bumps the evaluation generation.</summary>
public interface IFeatureFlagService
{
    Task<FeatureFlagResult<IReadOnlyList<FeatureFlagDto>>> ListAsync(CancellationToken ct = default);
    Task<FeatureFlagResult<FeatureFlagDto>> GetAsync(string key, CancellationToken ct = default);
    Task<FeatureFlagResult<FeatureFlagTenantOverridePageDto>> ListTenantOverridesAsync(
        string key, Guid? tenantId, int page, int pageSize, CancellationToken ct = default);
    Task<FeatureFlagResult<FeatureFlagDto>> CreateAsync(CreateFeatureFlagRequest request, CancellationToken ct = default);
    Task<FeatureFlagResult<FeatureFlagDto>> UpdateAsync(string key, UpdateFeatureFlagRequest request, CancellationToken ct = default);
    Task<FeatureFlagResult<FeatureFlagDto>> SetTenantOverrideAsync(
        string key, Guid tenantId, SetTenantOverrideRequest request, CancellationToken ct = default);
    Task<FeatureFlagResult<FeatureFlagDto>> RemoveTenantOverrideAsync(
        string key, Guid tenantId, string? reason, CancellationToken ct = default);
    Task<FeatureFlagResult<IReadOnlyList<FeatureFlagAuditDto>>> ListAuditAsync(
        string? key, int page, int pageSize, CancellationToken ct = default);

    /// <summary>Evaluated flags for the CALLER's resolved tenant (the
    /// tenant-plane read). The tenant comes from trusted context,
    /// never from the request.</summary>
    Task<FeatureFlagResult<EvaluatedFeatureFlagsDto>> GetEvaluatedForCurrentTenantAsync(
        CancellationToken ct = default);
}

/// <summary>Server-side evaluation for gated operations in other
/// modules (composed through Integration). Unknown key = disabled.</summary>
public interface IFeatureFlagEvaluator
{
    Task<bool> IsEnabledAsync(string key, Guid tenantId, CancellationToken ct = default);
    Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(Guid tenantId, CancellationToken ct = default);
}

/// <summary>Audit F-04 tenant-deletion purge: removes the tenant's
/// override rows. Flag definitions and audit rows are platform facts
/// and are retained. Idempotent.</summary>
public interface ITenantDataPurge
{
    Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default);
}
