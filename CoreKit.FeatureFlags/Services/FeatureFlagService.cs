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
        IValidator<SetTenantOverrideRequest>? overrideValidator = null)
    {
        _db = db; _tenant = tenant; _http = http; _time = time;
        _cache = cache; _options = options; _permissions = permissions;
        _rls = rls; _logger = logger;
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
        var overrides = await _db.TenantOverrides.AsNoTracking()
            .OrderBy(x => x.FeatureKey).ThenBy(x => x.TenantId).ToListAsync(ct);
        var byKey = overrides.GroupBy(x => x.FeatureKey)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<FeatureFlagTenantOverride>)g.ToArray());
        return FeatureFlagResult<IReadOnlyList<FeatureFlagDto>>.Success(
            rows.Select(r => ToDto(r, byKey.GetValueOrDefault(r.Key))).ToArray());
    }

    public async Task<FeatureFlagResult<FeatureFlagDto>> GetAsync(
        string key, CancellationToken ct = default)
    {
        if (!await IsPlatformManagerAsync(ct)) return Forbidden<FeatureFlagDto>();
        using var scope = _rls?.EnterSystem();
        var row = await _db.Features.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Key == NormalizeKey(key), ct);
        if (row is null) return NotFound<FeatureFlagDto>();
        var overrides = await OverridesForAsync(row.Key, ct);
        return FeatureFlagResult<FeatureFlagDto>.Success(ToDto(row, overrides));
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
        if (EntitlementDependencyFailure<FeatureFlagDto>(request.EntitlementKeyDependency) is { } dep)
            return dep;

        using var scope = _rls?.EnterSystem();
        var key = NormalizeKey(request.Key);
        if (await _db.Features.AnyAsync(x => x.Key == key, ct))
            return Fail<FeatureFlagDto>("feature_flags.key_exists",
                "A feature flag with this key already exists.", 409);

        var row = new FeatureFlag
        {
            Key = key,
            Name = request.Name.Trim(),
            Description = Clean(request.Description),
            OwningModule = request.OwningModule,
            Lifecycle = request.Lifecycle,
            DefaultEnabled = request.DefaultEnabled,
            Environments = JoinEnvironments(request.Environments),
            KillSwitch = false,
            EntitlementKeyDependency = Clean(request.EntitlementKeyDependency)?.ToLowerInvariant(),
            IntroducedInRelease = Clean(request.IntroducedInRelease),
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
        if (EntitlementDependencyFailure<FeatureFlagDto>(request.EntitlementKeyDependency) is { } dep)
            return dep;

        using var scope = _rls?.EnterSystem();
        var row = await _db.Features.FirstOrDefaultAsync(x => x.Key == NormalizeKey(key), ct);
        if (row is null) return NotFound<FeatureFlagDto>();
        var overrides = await OverridesForAsync(row.Key, ct);
        var before = SnapshotJson(row, overrides);
        var killSwitchWasEngaged = row.KillSwitch;

        row.Name = request.Name.Trim();
        row.Description = Clean(request.Description);
        row.Lifecycle = request.Lifecycle;
        row.DefaultEnabled = request.DefaultEnabled;
        row.Environments = JoinEnvironments(request.Environments);
        row.KillSwitch = request.KillSwitch;
        row.EntitlementKeyDependency = Clean(request.EntitlementKeyDependency)?.ToLowerInvariant();
        row.IntroducedInRelease = Clean(request.IntroducedInRelease);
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
        if (row is null) return NotFound<FeatureFlagDto>();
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
        if (row is null) return NotFound<FeatureFlagDto>();
        var overrides = (await OverridesForAsync(row.Key, ct)).ToList();
        var existing = await _db.TenantOverrides
            .FirstOrDefaultAsync(x => x.FeatureKey == row.Key && x.TenantId == tenantId, ct);
        if (existing is null)
            return Fail<FeatureFlagDto>("feature_flags.override_not_found",
                "This tenant has no override for this flag.", 404);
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
        var snapshot = await GetSnapshotAsync(ct);
        var normalized = NormalizeKey(key);
        if (!snapshot.Definitions.TryGetValue(normalized, out var definition))
        {
            if (_cache.ShouldWarnUnknown(normalized))
                _logger?.LogWarning(
                    "Feature flag {Key} is not defined; evaluating disabled (fail closed).",
                    normalized);
            return false;
        }
        snapshot.Overrides.TryGetValue((normalized, tenantId), out var state);
        return FeatureFlagEvaluator.Evaluate(definition,
            snapshot.Overrides.ContainsKey((normalized, tenantId)) ? state : null,
            _options.EnvironmentName,
            _options.InternalTenantIds.Contains(tenantId));
    }

    public async Task<EvaluatedFeatureFlagsDto> EvaluateAllAsync(
        Guid tenantId, CancellationToken ct = default)
    {
        var snapshot = await GetSnapshotAsync(ct);
        var isInternal = _options.InternalTenantIds.Contains(tenantId);
        var flags = snapshot.Definitions.Values
            .OrderBy(d => d.Key, StringComparer.Ordinal)
            .ToDictionary(d => d.Key, d => FeatureFlagEvaluator.Evaluate(d,
                snapshot.Overrides.TryGetValue((d.Key, tenantId), out var state) ? state : null,
                _options.EnvironmentName, isInternal),
                StringComparer.Ordinal);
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
        if (!_tenant.IsResolved || _tenant.Id is not { } tenantId)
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
        using var scope = _rls?.EnterSystem();
        var definitions = await _db.Features.AsNoTracking().ToListAsync(ct);
        var overrides = await _db.TenantOverrides.AsNoTracking().ToListAsync(ct);
        return _cache.Store(
            definitions.ToDictionary(r => r.Key, r => new FeatureFlagDefinition(
                r.Key, r.Lifecycle, r.DefaultEnabled, SplitEnvironments(r.Environments),
                r.KillSwitch), StringComparer.Ordinal),
            overrides.ToDictionary(o => (o.FeatureKey, o.TenantId), o => o.State),
            _time.GetUtcNow(), generationAtLoadStart);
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

    /// <summary>The entitlement dependency is informational (the flag
    /// never grants it) but checked: naming a key the application does
    /// not read would document a gate that does not exist.</summary>
    private static FeatureFlagResult<T>? EntitlementDependencyFailure<T>(string? dependency)
    {
        var cleaned = Clean(dependency);
        if (cleaned is null) return null;
        return KnownEntitlementKeys.IsKnown(cleaned)
            ? null
            : Fail<T>("feature_flags.entitlement_dependency_unknown",
                "The entitlement dependency is not a known entitlement key.");
    }

    private static FeatureFlagResult<T> NotFound<T>()
        => Fail<T>("feature_flags.not_found", "Feature flag was not found.", 404);

    private static string NormalizeKey(string? key) => (key ?? string.Empty).Trim().ToLowerInvariant();

    private static string? Clean(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string JoinEnvironments(IReadOnlyList<string> environments)
        => string.Join(",", environments.Select(e => e.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase));

    private static IReadOnlyList<string> SplitEnvironments(string joined)
        => joined.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static FeatureFlagDto ToDto(FeatureFlag row,
        IReadOnlyList<FeatureFlagTenantOverride>? overrides)
        => new(row.Key, row.Name, row.Description, row.OwningModule, row.Lifecycle,
            row.DefaultEnabled, SplitEnvironments(row.Environments), row.KillSwitch,
            row.EntitlementKeyDependency, row.IntroducedInRelease, row.ConfigRevision,
            row.CreatedAtUtc, row.UpdatedAtUtc,
            (overrides ?? Array.Empty<FeatureFlagTenantOverride>())
                .Select(o => new FeatureFlagTenantOverrideDto(
                    o.TenantId, o.State, o.Reason, o.ChangedBy, o.ChangedAtUtc))
                .ToArray());

    private static string SnapshotJson(FeatureFlag row,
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
            configRevision = row.ConfigRevision,
            overrides = overrides.Select(o => new
            {
                tenantId = o.TenantId,
                state = o.State.ToString(),
            }).ToArray(),
        });
}
