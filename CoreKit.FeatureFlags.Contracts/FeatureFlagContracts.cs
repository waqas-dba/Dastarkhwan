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
/// Environments is the stored environment allowlist (exact host
/// environment names, case-insensitive; a legacy "*" entry allows
/// every supported environment — writes normalize "*" to the explicit
/// supported list). An empty allowlist allows NO environment — fail
/// closed, never "all". EffectiveEnvironments is the allowlist after
/// wildcard expansion and intersection with the registry's supported
/// environments: the environments evaluation can actually turn on in.
/// ConcurrencyStamp must be echoed back on update (required) and may
/// be echoed on tenant-override writes (optional); a mismatch is a
/// 409, never a silent overwrite. RetiredInRelease is registry-owned
/// metadata (see <see cref="RegisteredFeatureFlag"/>): exposed here
/// for display, it never changes lifecycle or evaluation by itself.</summary>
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
    int BlockOverrideCount = 0,
    Guid ConcurrencyStamp = default,
    string? RetiredInRelease = null,
    IReadOnlyList<string>? EffectiveEnvironments = null);

/// <summary>One code-registered flag definition (the registry read,
/// GET /platform/feature-flags/registry). IsConfigured says whether a
/// stored configuration row exists yet; an unconfigured registered
/// flag evaluates disabled until synchronization/creation lands its
/// row. RetiredInRelease is informational release metadata only —
/// setting it does NOT retire the flag (no auto-force): an operator
/// still moves the lifecycle to Retired deliberately, so a release
/// note can never silently turn a feature off.</summary>
public sealed record RegisteredFeatureFlagDto(
    string Key,
    string Name,
    string? Description,
    string OwningModule,
    string? EntitlementKeyDependency,
    IReadOnlyList<string> SupportedEnvironments,
    string IntroducedInRelease,
    string? RetiredInRelease,
    bool IsConfigured);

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
/// "printing.enabled") and immutable afterwards. Only a key the code
/// registry declares can be configured, and a subscription
/// entitlement key can never be a flag key. New flags are always
/// created Proposed with DefaultEnabled false — deploy dark, enable
/// progressively.</summary>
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
    string? Reason = null,
    string? RetiredInRelease = null);

/// <summary>Update of a flag's mutable operational facts: lifecycle,
/// default, environment allowlist and kill switch. The registry-owned
/// identity facts (name, description, owning module, entitlement
/// dependency, introduced/retired release) are OPTIONAL echoes: omit
/// them (or send null) and the registry values stand untouched — the
/// slim admin dialog sends only the operational fields. An echo that
/// IS present must match the registry exactly or the write is refused
/// feature_flags.definition_immutable, never silently corrected (the
/// caller is looking at a stale registry). Lifecycle may jump
/// FORWARD to any later stage in this one update (Proposed →
/// InDevelopment → Preview → Released → Deprecated; skipping stages
/// is allowed, and a Disabled flag may restart directly at any of
/// them); any stage may move to Disabled or Retired; backward moves
/// are refused (switch off first, then restart), and Retired is
/// terminal/immutable except an exact no-op. One update writes one
/// audit row. KillSwitch is the
/// emergency stop: evaluated before every targeting leg. Reason is
/// recorded in the audit row; it is required when the kill switch is
/// ENGAGED (the off→on transition only, not on every edit while it
/// stays engaged) and on any transition that turns the flag on for
/// anyone new. ConcurrencyStamp is REQUIRED: echo the stamp from the
/// DTO you read; empty is a validation failure and a stale stamp is a
/// 409 feature_flags.concurrency_conflict. Environments may be
/// OMITTED or sent as null: the stored environment allowlist is then
/// preserved exactly, never rewritten to the effective (registry-
/// intersected) subset. That tolerance is what lets the emergency
/// stop engage and release without round-tripping environments —
/// including when a registry change has shrunk the effective list to
/// empty. An environments list that IS provided is validated as
/// before (at least one supported environment, "*" = every
/// supported environment).</summary>
public sealed record UpdateFeatureFlagRequest(
    FeatureFlagLifecycle Lifecycle,
    bool DefaultEnabled,
    IReadOnlyList<string>? Environments,
    bool KillSwitch,
    string? Reason = null,
    Guid ConcurrencyStamp = default,
    string? Name = null,
    string? Description = null,
    string? OwningModule = null,
    string? EntitlementKeyDependency = null,
    string? IntroducedInRelease = null,
    string? RetiredInRelease = null);

/// <summary>Set (create or replace) one tenant's override. Reason is
/// required for Allow (turning a business on is never anonymous) and
/// optional for Block. Allow is refused while the flag cannot
/// evaluate on for anyone — Proposed/InDevelopment, Disabled/Retired,
/// or kill switch engaged (feature_flags.kill_switch_engaged) — so
/// an override never silently takes effect later. Removing a Block
/// likewise requires a reason (it can turn the business on);
/// removing an Allow does not. ConcurrencyStamp is optional here:
/// when sent it must match the flag's current stamp or the write is
/// a 409.</summary>
public sealed record SetTenantOverrideRequest(
    TenantOverrideState State,
    string? Reason = null,
    Guid? ConcurrencyStamp = null);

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
/// operational availability but never creates or renames these facts.
/// RetiredInRelease, when set, must be a release id
/// (YYYY.MM.DD.N, the deployment-rollback release train) and is
/// validated at synchronization. It is deliberately NOT an
/// auto-retire trigger: synchronization never forces the lifecycle
/// to Retired from it, because the release that removes the code and
/// the operator decision to turn the flag off are separate acts —
/// the value is exposed on the DTO/registry read so administration
/// can see the planned retirement and act on it.</summary>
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
/// implemented, server-enforced feature gates; do not mirror
/// subscription entitlements as flags (synchronization refuses an
/// entitlement key registered as a flag key, and refuses a numeric
/// entitlement as a flag's dependency). Every entry is born dark at
/// synchronization (Proposed, default off, Nobody) until platform
/// administration deliberately moves it to Preview (assigned
/// businesses) or Released with the default on (everyone).</summary>
public static class KnownFeatureFlags
{
    /// <summary>Receipt and kitchen printing (the first consumer,
    /// owner-approved 2026-12-20). The Printing service evaluates
    /// this key server-side, after its permission checks, before
    /// generating a receipt/kitchen print document or changing
    /// printer settings. Viewing printer settings stays available
    /// when the flag is off, and test print is a local browser action
    /// with no server leg. There is deliberately NO entitlement
    /// dependency: printing has no plan entitlement, so the flag is
    /// a purely operational release/emergency control and inventing
    /// a dependency would couple it to a plan fact that does not
    /// exist.</summary>
    public const string PrintingEnabled = "printing.enabled";

    /// <summary>Phone push delivery (second consumer, owner
    /// 2026-12-21). The Notifications dispatcher evaluates this key
    /// server-side at EVERY send attempt for ALL categories
    /// including security and platform_ops: born dark (Nobody)
    /// until platform administration moves it to Preview (assigned
    /// businesses) or Released with the default on (everyone), and
    /// the kill switch stops queued retries. Device registration,
    /// preferences and in-app Alerts stay available while it is
    /// off. There is deliberately NO entitlement dependency: the
    /// notifications.push_alerts entitlement is a separate leg the
    /// dispatcher checks itself (all business categories, send
    /// time), and declaring it here would also gate the platform
    /// plane — which has no plan — through a tenant subscription
    /// lookup that can never pass.</summary>
    public const string NotificationsPushDelivery = "notifications.push_delivery";

    /// <summary>Google sign-in for business accounts (third
    /// consumer, owner-approved 2026-12-21). Identity evaluates
    /// this key server-side at start/callback/complete/link,
    /// after the Identity:Google config leg; born dark (Nobody)
    /// until platform administration releases it with the default
    /// on (everyone) — Preview assigned businesses cannot include
    /// a not-yet-authenticated user, so rollout is Nobody ->
    /// Everyone, and the kill switch stops new Google sign-ins
    /// without touching password login. Unlink/status stay
    /// available while it is off. No entitlement dependency:
    /// sign-in is not a plan feature.</summary>
    public const string IdentityGoogleSignIn = "identity.google_sign_in";

    /// <summary>Commission billing (fourth consumer, BILL-04,
    /// D-174). Subscription evaluates this key server-side at every
    /// accrual creation (hook + reconciliation sweep) and as a Live
    /// enablement precondition: born dark (Nobody) until platform
    /// administration moves it to Preview (assigned shadow
    /// businesses) or Released with the default on (everyone), and
    /// the kill switch pauses accrual creation — eligibility is the
    /// recorded enablement interval, so orders completing inside an
    /// interval during a pause accrue on release, while orders
    /// outside every interval never accrue. Already-issued
    /// commission bills stay visible and payable while it is off:
    /// the flag gates accrual creation and statement issuance only,
    /// never payment integrity. No entitlement dependency:
    /// commission is not a plan entitlement.</summary>
    public const string SubscriptionCommission = "subscription.commission";

    public static IReadOnlyList<RegisteredFeatureFlag> All { get; } = new[]
    {
        new RegisteredFeatureFlag(
            PrintingEnabled,
            "Receipt and kitchen printing",
            "Controls generating customer receipt and kitchen ticket print documents and changing printer settings. Viewing printer settings and test print stay available when this is off.",
            "Printing",
            EntitlementKeyDependency: null,
            SupportedEnvironments: new[] { "Development", "Staging", "Production" },
            IntroducedInRelease: "2026.12.20.1"),
        new RegisteredFeatureFlag(
            NotificationsPushDelivery,
            "Phone alerts (push delivery)",
            "Controls sending phone push alerts for orders, billing, account safety and platform work. Registering a phone, alert preferences and in-app Alerts stay available when this is off; queued alerts stop sending while it is off.",
            "Notifications",
            EntitlementKeyDependency: null,
            SupportedEnvironments: new[] { "Development", "Staging", "Production" },
            IntroducedInRelease: "2026.12.21.1"),
        new RegisteredFeatureFlag(
            IdentityGoogleSignIn,
            "Google sign-in",
            "Controls Continue with Google for business accounts on the central domain. Password sign-in, disconnecting Google and account settings stay available when this is off.",
            "Identity",
            EntitlementKeyDependency: null,
            SupportedEnvironments: new[] { "Development", "Staging", "Production" },
            IntroducedInRelease: "2026.12.21.1"),
        new RegisteredFeatureFlag(
            SubscriptionCommission,
            "Commission billing",
            "Controls working out commission on completed orders and issuing commission bills. Bills already issued stay visible and payable when this is off.",
            "Subscription",
            EntitlementKeyDependency: null,
            SupportedEnvironments: new[] { "Development", "Staging", "Production" },
            IntroducedInRelease: "2026.12.25.1"),
    };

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
    /// <summary>The code registry (every implemented flag definition,
    /// configured or not) for platform administration.</summary>
    Task<FeatureFlagResult<IReadOnlyList<RegisteredFeatureFlagDto>>> ListRegistryAsync(CancellationToken ct = default);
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
/// modules. Unknown key = disabled, and an empty tenant id
/// (Guid.Empty — a defaulted or unresolved tenant) is ALWAYS
/// disabled: evaluation fails closed, never on, for a caller that
/// cannot name its tenant. The tenant id must come from the
/// authenticated/resolved tenant context, never from client input,
/// and the caller must still enforce its own permission and
/// business rules (flag AND permission AND business).</summary>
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
