using System.Security.Claims;
using System.Text.Json;
using CoreKit.Access.Contracts;
using CoreKit.FeatureFlags.Contracts;
using CoreKit.FeatureFlags.Domain;
using CoreKit.FeatureFlags.Persistence;
using CoreKit.FeatureFlags.Validation;
using CoreKit.Subscription.Contracts;
using CoreKit.Tenant.Abstractions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.FeatureFlags.Services;

/// <summary>
/// The Feature Flags module service (VER-02). Management is
/// platform-only: every operation re-checks
/// platform.feature_flags.manage in-layer (the endpoint filter is the
/// first leg, never the only one), tenants have no write path, and
/// every write lands an append-only audit row in the same save, then
/// bumps the evaluation generation. Evaluation runs over the
/// generation-cached snapshot (30 s TTL backstop) through the single
/// precedence in <see cref="FeatureFlagEvaluator"/>.
///
/// Database scope: definitions/audit are platform facts under RLS
/// system+platform policies, so every database leg enters the system
/// scope explicitly after its permission leg passes (the FA-DB-01
/// shape). While RLS is disabled the scope is a no-op and behaviour is
/// identical.
/// </summary>
public sealed class FeatureFlagService : IFeatureFlagService, IFeatureFlagEvaluator, CoreKit.FeatureFlags.Contracts.ITenantDataPurge
{
    private readonly FeatureFlagsDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly FeatureFlagSnapshotCache _cache;
    private readonly FeatureFlagOptions _options;
    private readonly IFeatureFlagPermissionChecker? _permissions;
    private readonly ISubscriptionEntitlementReader? _subscriptions;
    private readonly ITenantIdLookup? _tenantLookup;
    private readonly IFeatureFlagRegistry _registry;
    private readonly IRlsSystemScope? _rls;
    private readonly ILogger<FeatureFlagService>? _logger;
    private readonly IValidator<CreateFeatureFlagRequest> _createValidator;
    private readonly IValidator<UpdateFeatureFlagRequest> _updateValidator;
    private readonly IValidator<SetTenantOverrideRequest> _overrideValidator;

    public FeatureFlagService(FeatureFlagsDbContext db, ICurrentTenant tenant,
        IHttpContextAccessor http, TimeProvider time,
        FeatureFlagSnapshotCache cache, FeatureFlagOptions options,
        IFeatureFlagPermissionChecker? permissions = null,
        IRlsSystemScope? rls = null,
        ILogger<FeatureFlagService>? logger = null,
        IValidator<CreateFeatureFlagRequest>? createValidator = null,
        IValidator<UpdateFeatureFlagRequest>? updateValidator = null,
        IValidator<SetTenantOverrideRequest>? overrideValidator = null,
        ISubscriptionEntitlementReader? subscriptions = null,
        IFeatureFlagRegistry? registry = null,
        ITenantIdLookup? tenantLookup = null)
    {
        _db = db; _tenant = tenant; _http = http; _time = time;
        _cache = cache; _options = options; _permissions = permissions;
        _rls = rls; _logger = logger;
        _subscriptions = subscriptions;
        _tenantLookup = tenantLookup;
        _registry = registry ?? new ApplicationFeatureFlagRegistry();
        _createValidator = createValidator ?? new CreateFeatureFlagRequestValidator();
        _updateValidator = updateValidator ?? new UpdateFeatureFlagRequestValidator();
        _overrideValidator = overrideValidator ?? new SetTenantOverrideRequestValidator();
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    private Guid? ActorId
    {
        get
        {
            var value = _http.HttpContext?.User.FindFirst("sub")?.Value
                ?? _http.HttpContext?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return Guid.TryParse(value, out var id) ? id : null;
        }
    }

    private static FeatureFlagResult<T> Fail<T>(string code, string message, int status = 400)
        => FeatureFlagResult<T>.Fail(code, message, status);

    private static FeatureFlagResult<T> Forbidden<T>()
        => Fail<T>("feature_flags.forbidden",
            "Feature flags are managed by platform administration only.", 403);

    /// <summary>Platform guard, fail closed on every non-granting
    /// shape: no actor, no checker wired, checker refusal or throw.</summary>
    private async Task<bool> IsPlatformManagerAsync(CancellationToken ct)
    {
        if (ActorId is null || _permissions is null) return false;
        try
        {
            return await _permissions.HasPlatformPermissionAsync(
                FeatureFlagPermissionNames.Manage, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Management reads
    // ------------------------------------------------------------------

    public async Task<FeatureFlagResult<IReadOnlyList<FeatureFlagDto>>> ListAsync(
        CancellationToken ct = default)
    {
        if (!await IsPlatformManagerAsync(ct)) return Forbidden<IReadOnlyList<FeatureFlagDto>>();
        using var scope = _rls?.EnterSystem();
        var rows = await _db.Features.AsNoTracking().OrderBy(x => x.Key).ToListAsync(ct);
        var counts = await _db.TenantOverrides.AsNoTracking()
            .GroupBy(x => new { x.FeatureKey, x.State })
            .Select(g => new { g.Key.FeatureKey, g.Key.State, Count = g.Count() })
            .ToListAsync(ct);
        return FeatureFlagResult<IReadOnlyList<FeatureFlagDto>>.Success(
            rows.Select(r =>
            {
                var stateCounts = counts.Where(c => c.FeatureKey == r.Key).ToArray();
                return ToDto(r, Array.Empty<FeatureFlagTenantOverride>(),
                    stateCounts.Sum(c => c.Count),
                    stateCounts.Where(c => c.State == TenantOverrideState.Allow).Sum(c => c.Count),
                    stateCounts.Where(c => c.State == TenantOverrideState.Block).Sum(c => c.Count));
            }).ToArray());
    }

    public async Task<FeatureFlagResult<IReadOnlyList<RegisteredFeatureFlagDto>>> ListRegistryAsync(
        CancellationToken ct = default)
    {
        if (!await IsPlatformManagerAsync(ct))
            return Forbidden<IReadOnlyList<RegisteredFeatureFlagDto>>();
        using var scope = _rls?.EnterSystem();
        var configured = (await _db.Features.AsNoTracking()
                .Select(x => x.Key).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        return FeatureFlagResult<IReadOnlyList<RegisteredFeatureFlagDto>>.Success(
            _registry.All.OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new RegisteredFeatureFlagDto(
                    x.Key, x.Name, x.Description, x.OwningModule,
                    x.EntitlementKeyDependency, x.SupportedEnvironments,
                    x.IntroducedInRelease, x.RetiredInRelease,
                    configured.Contains(x.Key)))
                .ToArray());
    }

    public async Task<FeatureFlagResult<FeatureFlagDto>> GetAsync(
        string key, CancellationToken ct = default)
    {
        if (!await IsPlatformManagerAsync(ct)) return Forbidden<FeatureFlagDto>();
        using var scope = _rls?.EnterSystem();
        var row = await _db.Features.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == NormalizeKey(key), ct);
        if (row is null || !_registry.TryGet(row.Key, out _)) return NotFound<FeatureFlagDto>();
        var overrides = await OverridesForAsync(row.Key, ct);
        return FeatureFlagResult<FeatureFlagDto>.Success(ToDto(row, overrides));
    }

    public async Task<FeatureFlagResult<FeatureFlagTenantOverridePageDto>> ListTenantOverridesAsync(
        string key, Guid? tenantId, int page, int pageSize, CancellationToken ct = default)
    {
        if (!await IsPlatformManagerAsync(ct)) return Forbidden<FeatureFlagTenantOverridePageDto>();
        using var scope = _rls?.EnterSystem();
        var normalizedKey = NormalizeKey(key);
        if (!_registry.TryGet(normalizedKey, out _)) return NotFound<FeatureFlagTenantOverridePageDto>();
        var normalizedPage = Math.Max(1, page);
        var normalizedSize = Math.Clamp(pageSize, 1, 100);
        var query = _db.TenantOverrides.AsNoTracking().Where(x => x.FeatureKey == normalizedKey);
        if (tenantId.HasValue && tenantId.Value != Guid.Empty)
            query = query.Where(x => x.TenantId == tenantId.Value);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(x => x.TenantId)
            .Skip((normalizedPage - 1) * normalizedSize).Take(normalizedSize).ToListAsync(ct);
        return FeatureFlagResult<FeatureFlagTenantOverridePageDto>.Success(new(
            normalizedPage, normalizedSize, total, rows.Select(ToOverrideDto).ToArray()));
    }

    public async Task<FeatureFlagResult<IReadOnlyList<FeatureFlagAuditDto>>> ListAuditAsync(
        string? key, int page, int pageSize, CancellationToken ct = default)
    {
        if (!await IsPlatformManagerAsync(ct))
            return Forbidden<IReadOnlyList<FeatureFlagAuditDto>>();
        using var scope = _rls?.EnterSystem();
        var query = _db.AuditLogs.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(key))
            query = query.Where(x => x.FeatureKey == NormalizeKey(key));
        var normalizedPage = Math.Max(1, page);
        var normalizedSize = Math.Clamp(pageSize, 1, 200);
        // Ordering: newest first. The Id tie-break makes the order
        // deterministic for rows sharing an OccurredAtUtc, but Id is a
        // random Guid, so within one timestamp tick it is NOT
        // insertion order. A truly monotonic tie-break needs a
        // sequence/identity column (schema migration) — registered
        // residual (final testing D3), not faked here.
        var rows = await query.OrderByDescending(x => x.OccurredAtUtc).ThenByDescending(x => x.Id)
            .Skip((normalizedPage - 1) * normalizedSize).Take(normalizedSize)
            .ToListAsync(ct);
        return FeatureFlagResult<IReadOnlyList<FeatureFlagAuditDto>>.Success(
            rows.Select(r => new FeatureFlagAuditDto(r.Id, r.FeatureKey, r.Operation,
                r.TenantId, r.ActorId, r.Reason, r.BeforeJson, r.AfterJson, r.OccurredAtUtc))
            .ToArray());
    }

    // ------------------------------------------------------------------
    // Management writes (audited, generation-bumping)
    // ------------------------------------------------------------------

    public async Task<FeatureFlagResult<FeatureFlagDto>> CreateAsync(
        CreateFeatureFlagRequest request, CancellationToken ct = default)
    {
        if (!await IsPlatformManagerAsync(ct)) return Forbidden<FeatureFlagDto>();
        if (request is null)
            return Fail<FeatureFlagDto>("feature_flags.validation", "Flag details are required.");
        if (await ValidationFailureAsync(_createValidator, request, ct) is { } invalid)
            return invalid;
        // A subscription entitlement key can never be configured as
        // a flag, registered or not (synchronization refuses it in
        // the code registry; this is the same rule on the write
        // path, so the two gates can never be mirrored by hand).
        if (KnownEntitlementKeys.IsKnown(request.Key))
            return Fail<FeatureFlagDto>("feature_flags.entitlement_key_reserved",
                "That key is a subscription plan feature, not a feature flag. Plan features and feature flags are separate switches.", 400);
        if (!_registry.TryGet(request.Key, out _))
            return Fail<FeatureFlagDto>("feature_flags.key_not_registered",
                "This feature is not registered in the application, so it cannot be configured.", 400);

        using var scope = _rls?.EnterSystem();
        var key = NormalizeKey(request.Key);
        if (await _db.Features.AnyAsync(x => x.Key == key, ct))
            return Fail<FeatureFlagDto>("feature_flags.key_exists",
                "A feature flag with this key already exists.", 409);

        // Registered definitions are synchronized at application startup.
        // This endpoint remains for compatibility, but cannot create or
        // overwrite developer-owned metadata from administrator input:
        // any registry-owned fact echoed in the request that does not
        // match the definition is refused, never silently corrected
        // (the caller is looking at a stale registry). Operational
        // fields (lifecycle/default) are not mismatches — creation is
        // always dark Proposed whatever was asked for.
        if (!_registry.TryGet(key, out var definition))
            return Fail<FeatureFlagDto>("feature_flags.key_not_registered",
                "This feature is not registered in the application, so it cannot be configured.", 400);
        if (DefinitionMismatch(request.Name, request.Description, request.OwningModule,
                request.EntitlementKeyDependency, request.IntroducedInRelease,
                request.RetiredInRelease, definition)
            || !EnvironmentsSupported(request.Environments, definition))
            return Fail<FeatureFlagDto>("feature_flags.definition_immutable",
                "Feature name, description, module, release, environments and subscription requirement are set by the application definition.");
        if (EntitlementDependencyFailure<FeatureFlagDto>(
                definition.EntitlementKeyDependency) is { } dependencyFailure)
            return dependencyFailure;
        var row = new FeatureFlag
        {
            Key = key,
            Name = definition.Name,
            Description = definition.Description,
            OwningModule = definition.OwningModule,
            Lifecycle = FeatureFlagLifecycle.Proposed,
            DefaultEnabled = false,
            // Requested environments, normalized ("*" = every
            // supported environment); still dark Proposed regardless.
            Environments = JoinEnvironments(
                NormalizeEnvironments(request.Environments, definition)),
            KillSwitch = false,
            EntitlementKeyDependency = definition.EntitlementKeyDependency,
            IntroducedInRelease = definition.IntroducedInRelease,
            ConfigRevision = 1,
            CreatedAtUtc = UtcNow,
            CreatedBy = ActorId,
        };
        _db.Features.Add(row);
        StageAudit(key, "feature_flag.created", tenantId: null, request.Reason,
            before: null, after: SnapshotJson(row, Array.Empty<FeatureFlagTenantOverride>()));
        if (await TrySaveAsync<FeatureFlagDto>(ct) is { } conflict) return conflict;
        _cache.BumpGeneration();
        _logger?.LogInformation("Feature flag {Key} created in lifecycle {Lifecycle}.",
            key, row.Lifecycle);
        return FeatureFlagResult<FeatureFlagDto>.Success(
            ToDto(row, Array.Empty<FeatureFlagTenantOverride>()));
    }

    public async Task<FeatureFlagResult<FeatureFlagDto>> UpdateAsync(
        string key, UpdateFeatureFlagRequest request, CancellationToken ct = default)
    {
        if (!await IsPlatformManagerAsync(ct)) return Forbidden<FeatureFlagDto>();
        if (request is null)
            return Fail<FeatureFlagDto>("feature_flags.validation", "Flag details are required.");
        if (await ValidationFailureAsync(_updateValidator, request, ct) is { } invalid)
            return invalid;

        using var scope = _rls?.EnterSystem();
        var normalized = NormalizeKey(key);
        if (!_registry.TryGet(normalized, out var registered))
            return Fail<FeatureFlagDto>("feature_flags.key_not_registered",
                "This feature is not registered in the application, so it cannot be configured.", 404);
        // Registry identity echoes are optional on update: absent
        // (null) keeps the registry value, present must match.
        if (DefinitionMismatch(request.Name, request.Description, request.OwningModule,
                request.EntitlementKeyDependency, request.IntroducedInRelease,
                request.RetiredInRelease, registered, absentKeepsRegistry: true))
            return Fail<FeatureFlagDto>("feature_flags.definition_immutable",
                "Feature name, description, module, release and subscription requirement are set by the application definition.");
        var row = await _db.Features.FirstOrDefaultAsync(x => x.Key == normalized, ct);
        if (row is null) return NotFound<FeatureFlagDto>();
        // Required stamp (emptiness is validator shape): a stale
        // writer gets a 409 before any other state rule, so it
        // reloads instead of acting on a flag that already moved.
        if (request.ConcurrencyStamp != row.ConcurrencyStamp)
            return ConcurrencyConflict<FeatureFlagDto>();
        // Environments omitted/null = preserve the stored allowlist
        // EXACTLY. The emergency stop must engage and release
        // without round-tripping environments: round-tripping the
        // effective (registry-intersected) list would silently
        // rewrite the stored list, and when a registry change has
        // shrunk the effective list to empty it would refuse the
        // emergency write outright. A list that IS provided is
        // validated and normalized exactly as before.
        var preserveEnvironments = request.Environments is null;
        IReadOnlyList<string> normalizedEnvironments;
        if (preserveEnvironments)
        {
            // Evaluation-facing shape of the preserved list (legacy
            // "*" expanded, unsupported names intersected away) for
            // the retired-no-op and turn-on checks below; the stored
            // string itself is written back untouched.
            normalizedEnvironments = EffectiveEnvironments(
                SplitEnvironments(row.Environments), registered);
        }
        else
        {
            if (!EnvironmentsSupported(request.Environments!, registered))
                return Fail<FeatureFlagDto>("feature_flags.environment_not_supported",
                    "Choose only environments supported by this feature.");
            // "*" normalizes to the explicit supported list
            // (canonical casing, deduplicated): the stored allowlist
            // always names real environments, so a later registry
            // change cannot widen it silently. Legacy stored "*"
            // still expands at read/eval.
            normalizedEnvironments = NormalizeEnvironments(request.Environments!, registered);
        }
        // Retired is terminal and immutable: the only PUT accepted is
        // an exact no-op (same lifecycle/default/environments/kill
        // switch), which writes nothing — no revision bump, no audit
        // row, no stamp rotation. Anything else is refused, so a
        // retired flag can never be quietly re-armed. The environment
        // leg is a SET comparison: reordering the same allowlist is
        // still a no-op, not a change.
        if (row.Lifecycle == FeatureFlagLifecycle.Retired)
        {
            var storedEnvironments = EffectiveEnvironments(
                SplitEnvironments(row.Environments), registered);
            var isNoOp = request.Lifecycle == FeatureFlagLifecycle.Retired
                && request.DefaultEnabled == row.DefaultEnabled
                && request.KillSwitch == row.KillSwitch
                && normalizedEnvironments.Count == storedEnvironments.Count
                && normalizedEnvironments.All(env => storedEnvironments.Contains(
                    env, StringComparer.OrdinalIgnoreCase));
            if (!isNoOp)
                return Fail<FeatureFlagDto>("feature_flags.retired_immutable",
                    "This feature is retired and cannot be changed.", 409);
            var currentOverrides = await OverridesForAsync(row.Key, ct);
            return FeatureFlagResult<FeatureFlagDto>.Success(ToDto(row, currentOverrides));
        }
        if (!CanTransition(row.Lifecycle, request.Lifecycle))
            return Fail<FeatureFlagDto>("feature_flags.lifecycle_transition_invalid",
                "A feature can move forward to any later stage in one change, but it cannot move backward. Switch it off first if it needs to start again from an earlier stage.");
        var overrides = await OverridesForAsync(row.Key, ct);
        // Reason rules are transition rules: engaging the kill switch
        // (off→on only — edits while it stays engaged need none), and
        // any change that turns the flag on for anyone who could not
        // see it before (lifecycle advance, default on, environment
        // added, kill switch released).
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            if (request.KillSwitch && !row.KillSwitch)
                return ReasonRequired("Give a reason when engaging the kill switch.");
            if (TurnsOnForAnyone(row, request, normalizedEnvironments, registered, overrides))
                return ReasonRequired("Give a reason when turning this feature on.");
        }
        var before = SnapshotJson(row, overrides);
        var killSwitchWasEngaged = row.KillSwitch;

        row.Lifecycle = request.Lifecycle;
        row.DefaultEnabled = request.DefaultEnabled;
        // Omitted environments: the stored allowlist string stands
        // exactly as it was (unsupported/legacy entries included),
        // so releasing an emergency stop restores the prior
        // audience and settings bit for bit.
        if (!preserveEnvironments)
            row.Environments = JoinEnvironments(normalizedEnvironments);
        row.KillSwitch = request.KillSwitch;
        row.ConfigRevision++;
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();

        var operation = request.KillSwitch && !killSwitchWasEngaged
            ? "feature_flag.kill_switch_engaged"
            : "feature_flag.updated";
        StageAudit(row.Key, operation, tenantId: null, request.Reason,
            before, SnapshotJson(row, overrides));
        if (await TrySaveAsync<FeatureFlagDto>(ct) is { } conflict) return conflict;
        _cache.BumpGeneration();
        _logger?.LogInformation(
            "Feature flag {Key} updated to revision {Revision} (lifecycle {Lifecycle}, kill switch {KillSwitch}).",
            row.Key, row.ConfigRevision, row.Lifecycle, row.KillSwitch);
        return FeatureFlagResult<FeatureFlagDto>.Success(ToDto(row, overrides));
    }

    public async Task<FeatureFlagResult<FeatureFlagDto>> SetTenantOverrideAsync(
        string key, Guid tenantId, SetTenantOverrideRequest request, CancellationToken ct = default)
    {
        if (!await IsPlatformManagerAsync(ct)) return Forbidden<FeatureFlagDto>();
        if (request is null || tenantId == Guid.Empty)
            return Fail<FeatureFlagDto>("feature_flags.validation",
                "A tenant and an override state are required.");
        if (await ValidationFailureAsync(_overrideValidator, request, ct) is { } invalid)
            return invalid;

        using var scope = _rls?.EnterSystem();
        var row = await _db.Features.FirstOrDefaultAsync(x => x.Key == NormalizeKey(key), ct);
        if (row is null || !_registry.TryGet(row.Key, out _)) return NotFound<FeatureFlagDto>();
        // Optional stamp: absent is accepted (the override surface
        // does not force a reload), present-but-stale is a 409.
        if (request.ConcurrencyStamp is { } stamp && stamp != row.ConcurrencyStamp)
            return ConcurrencyConflict<FeatureFlagDto>();
        if (request.State == TenantOverrideState.Allow
            && row.Lifecycle is FeatureFlagLifecycle.Proposed or FeatureFlagLifecycle.InDevelopment)
            return Fail<FeatureFlagDto>("feature_flags.lifecycle_not_ready_for_pilot",
                "Move the feature to Preview before turning it on for an individual business.");
        // Allow on a hard-off flag would be a lie in the audit trail
        // (it can never evaluate on): refuse it. Block stays allowed
        // at every lifecycle — emergency exclusion is always honest.
        if (request.State == TenantOverrideState.Allow
            && row.Lifecycle is FeatureFlagLifecycle.Disabled or FeatureFlagLifecycle.Retired)
            return Fail<FeatureFlagDto>("feature_flags.lifecycle_not_ready_for_pilot",
                "This feature is switched off for everyone, so it cannot be turned on for an individual business.");
        // Same honesty rule while the kill switch is engaged: an
        // Allow written now can never evaluate on, and would silently
        // take effect the moment the switch is released — a turn-on
        // nobody decided at that moment. Refuse it; Block stays
        // allowed (emergency exclusion is always honest).
        if (request.State == TenantOverrideState.Allow && row.KillSwitch)
            return Fail<FeatureFlagDto>("feature_flags.kill_switch_engaged",
                "The kill switch is on, so this feature cannot be turned on for an individual business. Release the kill switch first.");
        // The tenant must exist. No lookup wired (or the lookup
        // failing) fails CLOSED — an override for a guessed/deleted
        // tenant id must never be written on a permissive guess.
        if (_tenantLookup is null)
            return Fail<FeatureFlagDto>("feature_flags.tenant_lookup_unavailable",
                "Business lookup is unavailable, so the override cannot be saved.", 503);
        bool tenantExists;
        try
        {
            tenantExists = await _tenantLookup.ExistsAsync(tenantId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger?.LogWarning(ex,
                "Feature flag {Key} override refused: tenant existence could not be verified.", row.Key);
            return Fail<FeatureFlagDto>("feature_flags.tenant_lookup_unavailable",
                "Business lookup is unavailable, so the override cannot be saved.", 503);
        }
        if (!tenantExists)
            return Fail<FeatureFlagDto>("feature_flags.tenant_not_found",
                "That business was not found.", 404);
        var overrides = (await OverridesForAsync(row.Key, ct)).ToList();
        var before = SnapshotJson(row, overrides);

        var existing = await _db.TenantOverrides
            .FirstOrDefaultAsync(x => x.FeatureKey == row.Key && x.TenantId == tenantId, ct);
        if (existing is null)
        {
            existing = new FeatureFlagTenantOverride
            {
                Id = Guid.NewGuid(), FeatureKey = row.Key, TenantId = tenantId,
            };
            _db.TenantOverrides.Add(existing);
            overrides.Add(existing);
        }
        existing.State = request.State;
        existing.Reason = Clean(request.Reason);
        existing.ChangedBy = ActorId;
        existing.ChangedAtUtc = UtcNow;
        TouchRevision(row);
        StageAudit(row.Key, "feature_flag.tenant_override_set", tenantId, request.Reason,
            before, SnapshotJson(row, overrides));
        if (await TrySaveAsync<FeatureFlagDto>(ct) is { } conflict) return conflict;
        _cache.BumpGeneration();
        return FeatureFlagResult<FeatureFlagDto>.Success(ToDto(row, overrides));
    }

    public async Task<FeatureFlagResult<FeatureFlagDto>> RemoveTenantOverrideAsync(
        string key, Guid tenantId, string? reason, CancellationToken ct = default)
    {
        if (!await IsPlatformManagerAsync(ct)) return Forbidden<FeatureFlagDto>();
        if (tenantId == Guid.Empty)
            return Fail<FeatureFlagDto>("feature_flags.validation", "A tenant is required.");
        if (reason is { Length: > 500 })
            return Fail<FeatureFlagDto>("feature_flags.validation",
                "The reason must be at most 500 characters.");

        using var scope = _rls?.EnterSystem();
        var row = await _db.Features.FirstOrDefaultAsync(x => x.Key == NormalizeKey(key), ct);
        if (row is null || !_registry.TryGet(row.Key, out _)) return NotFound<FeatureFlagDto>();
        var overrides = (await OverridesForAsync(row.Key, ct)).ToList();
        var existing = await _db.TenantOverrides
            .FirstOrDefaultAsync(x => x.FeatureKey == row.Key && x.TenantId == tenantId, ct);
        if (existing is null)
            return Fail<FeatureFlagDto>("feature_flags.override_not_found",
                "This tenant has no override for this flag.", 404);
        // Removing a Block can turn the feature ON for this business
        // (it falls back to the lifecycle default), so it carries a
        // reason like every other turn-on. Removing an Allow only
        // turns a business off and needs none.
        if (existing.State == TenantOverrideState.Block
            && string.IsNullOrWhiteSpace(reason))
            return ReasonRequired(
                "Give a reason when removing a block: this can turn the feature on for this business.");
        var before = SnapshotJson(row, overrides);
        _db.TenantOverrides.Remove(existing);
        overrides.RemoveAll(x => x.TenantId == tenantId);
        TouchRevision(row);
        StageAudit(row.Key, "feature_flag.tenant_override_removed", tenantId, reason,
            before, SnapshotJson(row, overrides));
        if (await TrySaveAsync<FeatureFlagDto>(ct) is { } conflict) return conflict;
        _cache.BumpGeneration();
        return FeatureFlagResult<FeatureFlagDto>.Success(ToDto(row, overrides));
    }

    // ------------------------------------------------------------------
    // Evaluation
    // ------------------------------------------------------------------

    public async Task<bool> IsEnabledAsync(string key, Guid tenantId, CancellationToken ct = default)
    {
        // An empty tenant id is a defaulted/unresolved caller, never
        // a real business: fail closed before any snapshot,
        // override, internal-tenant or entitlement leg can answer
        // on for it (a Released/default-on flag previously
        // evaluated true for Guid.Empty).
        if (tenantId == Guid.Empty) return false;
        var snapshot = await GetSnapshotAsync(ct);
        var normalized = NormalizeKey(key);
        return await IsEnabledFromSnapshotAsync(normalized, tenantId, snapshot, ct);
    }

    private async Task<bool> IsEnabledFromSnapshotAsync(string normalized, Guid tenantId,
        FeatureFlagSnapshot snapshot, CancellationToken ct)
    {
        if (tenantId == Guid.Empty) return false;
        // An entitlement key is never a flag key, even if a stored
        // row and a registry entry somehow carry one (sync and the
        // create path refuse it; evaluation is the last leg).
        if (KnownEntitlementKeys.IsKnown(normalized)) return false;
        if (!snapshot.Definitions.TryGetValue(normalized, out var definition))
        {
            if (_cache.ShouldWarnUnknown(normalized))
                _logger?.LogWarning(
                    "Feature flag {Key} is not defined; evaluating disabled (fail closed).",
                    normalized);
            return false;
        }
        snapshot.Overrides.TryGetValue((normalized, tenantId), out var state);
        var enabled = FeatureFlagEvaluator.Evaluate(definition,
            snapshot.Overrides.ContainsKey((normalized, tenantId)) ? state : null,
            _options.EnvironmentName,
            _options.InternalTenantIds.Contains(tenantId));
        if (!enabled || !_registry.TryGet(normalized, out var registered)
            || registered.EntitlementKeyDependency is not { } dependency)
            return enabled;
        if (_subscriptions is null) return false;
        try
        {
            return await _subscriptions.HasFeatureAsync(tenantId, dependency, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _logger?.LogWarning("Feature flag {Key} was disabled because its subscription entitlement could not be verified.", normalized);
            return false;
        }
    }

    public async Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        // Empty tenant: no flag is on and none is listed (absence
        // is disabled on every client) — the same fail-closed rule
        // as the single-key evaluation.
        if (tenantId == Guid.Empty)
            return new EvaluatedFeatureFlagsDto(tenantId, _options.EnvironmentName,
                _cache.Generation, new Dictionary<string, bool>(StringComparer.Ordinal));
        var snapshot = await GetSnapshotAsync(ct);
        var flags = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var definition in snapshot.Definitions.Values.OrderBy(d => d.Key, StringComparer.Ordinal))
            flags[definition.Key] = await IsEnabledFromSnapshotAsync(definition.Key, tenantId, snapshot, ct);
        return new EvaluatedFeatureFlagsDto(tenantId, _options.EnvironmentName,
            snapshot.Generation, flags);
    }

    public async Task<FeatureFlagResult<EvaluatedFeatureFlagsDto>>
        GetEvaluatedForCurrentTenantAsync(CancellationToken ct = default)
    {
        // Tenant-plane read: the tenant is the trusted resolved
        // context, never a request value. No permission leg — the
        // evaluated set is presentation facts for the caller's own
        // tenant (every gated operation re-evaluates server-side).
        if (!_tenant.IsResolved || _tenant.Id is not { } tenantId
            || tenantId == Guid.Empty)
            return Fail<EvaluatedFeatureFlagsDto>("tenant.required",
                "A resolved tenant is required.", 400);
        return FeatureFlagResult<EvaluatedFeatureFlagsDto>.Success(
            await EvaluateAllAsync(tenantId, ct));
    }

    private async Task<FeatureFlagSnapshot> GetSnapshotAsync(CancellationToken ct)
    {
        if (_cache.TryGetFresh(_time.GetUtcNow(), out var fresh)) return fresh;
        // Capture the generation BEFORE loading: a write landing
        // mid-load bumps it, and Store then refuses to install this
        // (possibly pre-write) snapshot for later evaluations.
        var generationAtLoadStart = _cache.Generation;
        try
        {
            using var scope = _rls?.EnterSystem();
            var definitions = await _db.Features.AsNoTracking().ToListAsync(ct);
            var overrides = await _db.TenantOverrides.AsNoTracking().ToListAsync(ct);
            return _cache.Store(
                definitions.Where(r => _registry.TryGet(r.Key, out _))
                    .ToDictionary(r => r.Key, r => new FeatureFlagDefinition(
                        r.Key, r.Lifecycle, r.DefaultEnabled,
                        // Effective environments: a legacy stored "*"
                        // expands to the supported list; explicit
                        // entries are intersected with it.
                        _registry.TryGet(r.Key, out var registered)
                            ? EffectiveEnvironments(SplitEnvironments(r.Environments), registered)
                            : Array.Empty<string>(),
                        r.KillSwitch), StringComparer.Ordinal),
                overrides.Where(o => _registry.TryGet(o.FeatureKey, out _))
                    .ToDictionary(o => (o.FeatureKey, o.TenantId), o => o.State),
                _time.GetUtcNow(), generationAtLoadStart);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Fail CLOSED on any database failure: an empty snapshot
            // evaluates every flag disabled (unknown-key rule), so a
            // database outage can never turn features ON. The failure
            // is NOT cached — the next evaluation retries the load —
            // and caller cancellation still propagates untouched.
            _logger?.LogError(ex,
                "Feature flag snapshot could not be loaded; evaluating all flags disabled (fail closed).");
            return new FeatureFlagSnapshot(generationAtLoadStart, _time.GetUtcNow(),
                new Dictionary<string, FeatureFlagDefinition>(StringComparer.Ordinal),
                new Dictionary<(string, Guid), TenantOverrideState>());
        }
    }

    // ------------------------------------------------------------------
    // Tenant purge (F-04)
    // ------------------------------------------------------------------

    public async Task PurgeTenantDataAsync(Guid tenantId, CancellationToken ct = default)
    {
        using var scope = _rls?.EnterSystem();
        var rows = await _db.TenantOverrides.Where(x => x.TenantId == tenantId).ToListAsync(ct);
        if (rows.Count == 0) return;
        // Audit survives the purge (append-only): one row per flag
        // whose override is removed, in the same save, so history
        // shows the override existed and why it vanished. Re-firing
        // the purge finds no rows and adds no duplicate audit.
        foreach (var row in rows)
            StageAudit(row.FeatureKey, "feature_flag.tenant_override_purged",
                tenantId, "Tenant permanently deleted; override purged.",
                JsonSerializer.Serialize(new
                {
                    tenantId,
                    state = row.State.ToString(),
                }),
                after: null);
        _db.TenantOverrides.RemoveRange(rows);
        await _db.SaveChangesAsync(ct);
        _cache.BumpGeneration();
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private void TouchRevision(FeatureFlag row)
    {
        row.ConfigRevision++;
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
    }

    private async Task<IReadOnlyList<FeatureFlagTenantOverride>> OverridesForAsync(
        string key, CancellationToken ct)
        => await _db.TenantOverrides.AsNoTracking()
            .Where(x => x.FeatureKey == key).OrderBy(x => x.TenantId).ToListAsync(ct);

    private void StageAudit(string key, string operation, Guid? tenantId, string? reason,
        string? before, string? after)
        => _db.AuditLogs.Add(new FeatureFlagAuditLog
        {
            Id = Guid.NewGuid(),
            FeatureKey = key,
            Operation = operation,
            TenantId = tenantId,
            ActorId = ActorId,
            Reason = Clean(reason),
            BeforeJson = before,
            AfterJson = after,
            OccurredAtUtc = UtcNow,
        });

    private async Task<FeatureFlagResult<T>?> TrySaveAsync<T>(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail<T>("feature_flags.concurrency_conflict",
                "This flag was changed by someone else. Reload and try again.", 409);
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            return Fail<T>("feature_flags.conflict",
                "The change conflicts with existing data. Reload and try again.", 409);
        }
    }

    private async Task<FeatureFlagResult<FeatureFlagDto>?> ValidationFailureAsync<TRequest>(
        IValidator<TRequest> validator, TRequest request, CancellationToken ct)
    {
        var result = await validator.ValidateAsync(request, ct);
        if (result.IsValid) return null;
        var errors = result.Errors
            .Select(e => new FeatureFlagFieldError(
                char.ToLowerInvariant(e.PropertyName[0]) + e.PropertyName[1..], e.ErrorMessage))
            .ToArray();
        return FeatureFlagResult<FeatureFlagDto>.Fail(
            "feature_flags.validation", errors[0].Message, 400, errors);
    }

    /// <summary>The entitlement dependency is an evaluated AND-gate
    /// (the flag never grants it): naming a key the application does
    /// not read would document a gate that does not exist, and a
    /// numeric entitlement (a limit) read as on/off would be a
    /// silently wrong gate. Synchronization enforces the same rule
    /// on the code registry; this is the write-path leg.</summary>
    private static FeatureFlagResult<T>? EntitlementDependencyFailure<T>(string? dependency)
    {
        var cleaned = Clean(dependency);
        if (cleaned is null) return null;
        if (!KnownEntitlementKeys.TryGet(cleaned, out var known))
            return Fail<T>("feature_flags.entitlement_dependency_invalid",
                "The subscription requirement is not a known plan feature.");
        return known.Type == EntitlementType.Boolean
            ? null
            : Fail<T>("feature_flags.entitlement_dependency_invalid",
                "The subscription requirement must be an on/off plan feature, not a numeric limit.");
    }

    private static FeatureFlagResult<T> NotFound<T>()
        => Fail<T>("feature_flags.not_found", "Feature flag was not found.", 404);

    private static string NormalizeKey(string? key) => (key ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>Lifecycle moves, in ONE update (the admin dialog picks
    /// the target stage; it must not have to walk stage by stage,
    /// which would demand a reason per hop and scatter one decision
    /// across several audit rows):
    /// - any FORWARD jump along Proposed → InDevelopment → Preview →
    ///   Released → Deprecated (skipping stages is allowed);
    /// - Disabled → any stage on that chain (a restart may land
    ///   directly where the operator wants it);
    /// - any stage → Disabled or Retired;
    /// - NO backward move on the chain — going back means switching
    ///   off (Disabled) first, then restarting forward;
    /// - Retired is terminal (the immutable no-op leg above handles
    ///   the only PUT a retired flag accepts).
    /// One accepted PUT writes exactly one audit row whose
    /// before/after snapshots name both ends of the jump, and the
    /// reason rule judges the NET turn-on of the whole jump
    /// (TurnsOnForAnyone), unchanged.</summary>
    private static bool CanTransition(FeatureFlagLifecycle current, FeatureFlagLifecycle next)
    {
        if (current == next) return true;
        if (current == FeatureFlagLifecycle.Retired) return false;
        if (next is FeatureFlagLifecycle.Disabled or FeatureFlagLifecycle.Retired)
            return true;
        if (current == FeatureFlagLifecycle.Disabled) return true;
        return ChainRank(next) > ChainRank(current);
    }

    /// <summary>Position on the forward chain. Disabled/Retired are
    /// off-chain (handled before this is consulted); the enum values
    /// cannot be compared directly because Disabled (4) sits between
    /// Released (3) and Deprecated (5).</summary>
    private static int ChainRank(FeatureFlagLifecycle lifecycle) => lifecycle switch
    {
        FeatureFlagLifecycle.Proposed => 0,
        FeatureFlagLifecycle.InDevelopment => 1,
        FeatureFlagLifecycle.Preview => 2,
        FeatureFlagLifecycle.Released => 3,
        FeatureFlagLifecycle.Deprecated => 4,
        _ => -1,
    };

    private static string? Clean(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string JoinEnvironments(IReadOnlyList<string> environments)
        => string.Join(",", environments.Select(e => e.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase));

    private static IReadOnlyList<string> SplitEnvironments(string joined)
        => joined.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private FeatureFlagDto ToDto(FeatureFlag row,
        IReadOnlyList<FeatureFlagTenantOverride>? overrides,
        int overrideCount = 0, int allowOverrideCount = 0, int blockOverrideCount = 0)
    {
        var isRegistered = _registry.TryGet(row.Key, out var registered);
        var stored = SplitEnvironments(row.Environments);
        return new FeatureFlagDto(row.Key, row.Name, row.Description, row.OwningModule,
            row.Lifecycle, row.DefaultEnabled, stored, row.KillSwitch,
            row.EntitlementKeyDependency, row.IntroducedInRelease, row.ConfigRevision,
            row.CreatedAtUtc, row.UpdatedAtUtc,
            (overrides ?? Array.Empty<FeatureFlagTenantOverride>()).Select(ToOverrideDto).ToArray(),
            isRegistered ? registered.SupportedEnvironments : Array.Empty<string>(),
            isRegistered, overrideCount, allowOverrideCount, blockOverrideCount,
            row.ConcurrencyStamp,
            isRegistered ? registered.RetiredInRelease : null,
            isRegistered
                ? EffectiveEnvironments(stored, registered)
                : Array.Empty<string>());
    }

    /// <summary>Registry-owned facts echoed by a write must match the
    /// definition exactly (entitlement key case-insensitively, the
    /// historical rule). Create is strict: every echo is compared,
    /// null included. Update passes absentKeepsRegistry: a null echo
    /// means "not sent — keep the registry value" and is skipped,
    /// while any present value (empty string included) must match.</summary>
    private static bool DefinitionMismatch(string? name, string? description,
        string? owningModule, string? entitlementKeyDependency,
        string? introducedInRelease, string? retiredInRelease,
        RegisteredFeatureFlag definition, bool absentKeepsRegistry = false)
        => ((!absentKeepsRegistry || name is not null)
               && !string.Equals(name?.Trim(), definition.Name, StringComparison.Ordinal))
           || ((!absentKeepsRegistry || description is not null)
               && Clean(description) != definition.Description)
           || (owningModule is not null
               && !string.Equals(owningModule.Trim(), definition.OwningModule, StringComparison.Ordinal))
           || ((!absentKeepsRegistry || entitlementKeyDependency is not null)
               && !string.Equals(Clean(entitlementKeyDependency), definition.EntitlementKeyDependency,
                   StringComparison.OrdinalIgnoreCase))
           || ((!absentKeepsRegistry || introducedInRelease is not null)
               && Clean(introducedInRelease) != definition.IntroducedInRelease)
           || ((!absentKeepsRegistry || retiredInRelease is not null)
               && Clean(retiredInRelease) != definition.RetiredInRelease);

    /// <summary>Every requested environment is supported, where "*"
    /// means "every supported environment" and is always supported.</summary>
    private static bool EnvironmentsSupported(IReadOnlyList<string> environments,
        RegisteredFeatureFlag definition)
        => environments.All(env => env.Trim() == "*"
            || definition.SupportedEnvironments.Any(supported => supported == "*"
                || string.Equals(env.Trim(), supported, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Write normalization: "*" expands to the explicit
    /// supported list, explicit names take the registry's canonical
    /// casing, duplicates collapse. A registry that itself supports
    /// "*" (any environment) keeps "*" as the stored value.</summary>
    private static IReadOnlyList<string> NormalizeEnvironments(
        IReadOnlyList<string> environments, RegisteredFeatureFlag definition)
    {
        if (definition.SupportedEnvironments.Any(s => s == "*"))
            return environments.Any(e => e.Trim() == "*")
                ? new[] { "*" }
                : environments.Select(e => e.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (environments.Any(e => e.Trim() == "*"))
            return definition.SupportedEnvironments.ToArray();
        return environments
            .Select(env => definition.SupportedEnvironments.First(supported =>
                string.Equals(env.Trim(), supported, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Read/evaluation expansion of a stored allowlist: "*"
    /// becomes the supported list, explicit entries are intersected
    /// with it (canonical casing). Unsupported stored names — left
    /// behind by a registry change — never evaluate on.</summary>
    private static IReadOnlyList<string> EffectiveEnvironments(
        IReadOnlyList<string> stored, RegisteredFeatureFlag definition)
    {
        if (definition.SupportedEnvironments.Any(s => s == "*"))
            return stored.Any(e => e == "*") ? new[] { "*" } : stored.ToArray();
        if (stored.Any(e => e == "*"))
            return definition.SupportedEnvironments.ToArray();
        return definition.SupportedEnvironments
            .Where(supported => stored.Any(env =>
                string.Equals(env, supported, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }

    /// <summary>True when the proposed state evaluates ON for some
    /// (environment, audience) pair the stored state evaluates OFF
    /// for. Audiences: ordinary tenants, internal/test tenants, and
    /// Allow-override tenants (only when such an override exists —
    /// a hypothetical pilot is not "anyone"). This one predicate
    /// covers lifecycle advance, default-on, environment added and
    /// kill-switch release without enumerating transitions.</summary>
    private static bool TurnsOnForAnyone(FeatureFlag row, UpdateFeatureFlagRequest request,
        IReadOnlyList<string> normalizedEnvironments, RegisteredFeatureFlag registered,
        IReadOnlyList<FeatureFlagTenantOverride> overrides)
    {
        var before = new FeatureFlagDefinition(row.Key, row.Lifecycle, row.DefaultEnabled,
            EffectiveEnvironments(SplitEnvironments(row.Environments), registered),
            row.KillSwitch);
        var after = new FeatureFlagDefinition(row.Key, request.Lifecycle,
            request.DefaultEnabled, normalizedEnvironments, request.KillSwitch);
        var environments = before.Environments.Concat(after.Environments)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var audiences = new List<(TenantOverrideState? Override, bool Internal)>
        {
            (null, false),
            (null, true),
        };
        if (overrides.Any(o => o.State == TenantOverrideState.Allow))
            audiences.Add((TenantOverrideState.Allow, false));
        return environments.Any(env => audiences.Any(audience =>
            !FeatureFlagEvaluator.Evaluate(before, audience.Override, env, audience.Internal)
            && FeatureFlagEvaluator.Evaluate(after, audience.Override, env, audience.Internal)));
    }

    private static FeatureFlagResult<FeatureFlagDto> ReasonRequired(string message)
        => FeatureFlagResult<FeatureFlagDto>.Fail("feature_flags.validation", message, 400,
            new[] { new FeatureFlagFieldError("reason", message) });

    private static FeatureFlagResult<T> ConcurrencyConflict<T>()
        => Fail<T>("feature_flags.concurrency_conflict",
            "This flag was changed by someone else. Reload and try again.", 409);

    private static FeatureFlagTenantOverrideDto ToOverrideDto(FeatureFlagTenantOverride o)
        => new(o.TenantId, o.State, o.Reason, o.ChangedBy, o.ChangedAtUtc);

    private string SnapshotJson(FeatureFlag row,
        IReadOnlyList<FeatureFlagTenantOverride> overrides)
        => JsonSerializer.Serialize(new
        {
            key = row.Key,
            name = row.Name,
            owningModule = row.OwningModule,
            lifecycle = row.Lifecycle.ToString(),
            defaultEnabled = row.DefaultEnabled,
            environments = SplitEnvironments(row.Environments),
            killSwitch = row.KillSwitch,
            entitlementKeyDependency = row.EntitlementKeyDependency,
            introducedInRelease = row.IntroducedInRelease,
            retiredInRelease = _registry.TryGet(row.Key, out var registered)
                ? registered.RetiredInRelease
                : null,
            configRevision = row.ConfigRevision,
            overrides = overrides.Select(o => new
            {
                tenantId = o.TenantId,
                state = o.State.ToString(),
            }).ToArray(),
        });
}
