using System.Security.Claims;
using System.Text.Json;
using CoreKit.Access.Contracts;
using CoreKit.Delivery.Contracts;
using CoreKit.Delivery.Domain;
using CoreKit.Delivery.Persistence;
using CoreKit.Delivery.Validation;
using CoreKit.Tenant.Abstractions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Delivery.Services;

/// <summary>
/// The Delivery module service: branch delivery settings, serviceability/
/// fee quote, rider assignment, delivery fulfilment lifecycle + history,
/// and board reads. Extracted from Store (settings/channels delivery leg)
/// and Orders (rider assignment + delivery fulfilment) with behaviour
/// parity. Cross-module facts arrive only through the Delivery.Contracts
/// ports (implemented in Integration); this module references no Store/
/// Orders/Subscription contracts.
/// </summary>
public sealed partial class DeliveryService : IDeliveryService
{
    private readonly DeliveryDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly IDeliveryPermissionChecker? _permissions;
    private readonly IDeliveryTenantStatusChecker? _tenantStatus;
    private readonly IDeliveryBranchPort? _branches;
    private readonly IDeliveryMembershipPort? _membership;
    private readonly IDeliveryEntitlementPort? _entitlements;
    private readonly IDeliveryOrderPort? _orders;
    private readonly IDeliveryCodPort? _cod;
    private readonly IDeliveryNotificationPort? _notify;
    private readonly IRlsSystemScope? _rls;
    private readonly ILogger<DeliveryService>? _logger;
    private readonly IValidator<UpdateDeliverySettingsRequest> _settingsValidator;
    private readonly IValidator<DeliveryCheckRequest> _checkValidator;
    private readonly IValidator<DeliveryTransitionRequest> _transitionValidator;
    private readonly IValidator<AssignDeliveryRiderRequest> _assignValidator;
    private readonly IBranchAccessGuard? _branchGuard;
    private readonly DeliveryOptions _options;
    private readonly IValidator<CreateDeliveryZoneRequest> _createZoneValidator;
    private readonly IValidator<UpdateDeliveryZoneRequest> _updateZoneValidator;

    public DeliveryService(DeliveryDbContext db, ICurrentTenant tenant, IHttpContextAccessor http,
        TimeProvider time,
        IDeliveryPermissionChecker? permissions = null,
        IDeliveryTenantStatusChecker? tenantStatus = null,
        IDeliveryBranchPort? branches = null,
        IDeliveryMembershipPort? membership = null,
        IDeliveryEntitlementPort? entitlements = null,
        IDeliveryOrderPort? orders = null,
        IRlsSystemScope? rls = null,
        ILogger<DeliveryService>? logger = null,
        IValidator<UpdateDeliverySettingsRequest>? settingsValidator = null,
        IValidator<DeliveryCheckRequest>? checkValidator = null,
        IValidator<DeliveryTransitionRequest>? transitionValidator = null,
        IValidator<AssignDeliveryRiderRequest>? assignValidator = null,
        IDeliveryCodPort? cod = null,
        IBranchAccessGuard? branchGuard = null,
        IOptions<DeliveryOptions>? options = null,
        IValidator<CreateDeliveryZoneRequest>? createZoneValidator = null,
        IValidator<UpdateDeliveryZoneRequest>? updateZoneValidator = null,
        IDeliveryNotificationPort? notify = null)
    {
        _db = db; _tenant = tenant; _http = http; _time = time;
        _permissions = permissions; _tenantStatus = tenantStatus;
        _branches = branches; _membership = membership;
        _entitlements = entitlements; _orders = orders; _cod = cod;
        _rls = rls; _logger = logger;
        _settingsValidator = settingsValidator ?? new UpdateDeliverySettingsRequestValidator();
        _checkValidator = checkValidator ?? new DeliveryCheckRequestValidator();
        _transitionValidator = transitionValidator ?? new DeliveryTransitionRequestValidator();
        _assignValidator = assignValidator ?? new AssignDeliveryRiderRequestValidator();
        _branchGuard = branchGuard;
        _options = options?.Value ?? new DeliveryOptions();
        _createZoneValidator = createZoneValidator ?? new CreateDeliveryZoneRequestValidator();
        _updateZoneValidator = updateZoneValidator ?? new UpdateDeliveryZoneRequestValidator();
        _notify = notify;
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
    private Guid? CurrentTenantId => _tenant.IsResolved ? _tenant.Id : null;

    private static DeliveryResult<T> Fail<T>(string code, string message, int status = 400)
        => DeliveryResult<T>.Fail(code, message, status);

    /// <summary>OB-09: validation failure with every field error; the
    /// detail message remains the first error, exactly as before.</summary>
    private static DeliveryResult<T> Fail<T>(string code, ValidationFailure failure, int status = 400)
        => DeliveryResult<T>.Fail(code, failure.Message, status, failure.FieldErrors);

    private readonly record struct ValidationFailure(
        string Message, IReadOnlyList<DeliveryFieldError> FieldErrors);

    private async Task<DeliveryResult<T>?> GuardAsync<T>(string permission, bool fresh, CancellationToken ct)
    {
        if (ActorId is null || _permissions is null)
            return Fail<T>("delivery.forbidden", "The current user does not have permission to perform this delivery operation.", 403);
        var allowed = fresh
            ? await _permissions.HasFreshPermissionAsync(permission, ct)
            : await _permissions.HasPermissionAsync(permission, ct);
        if (!allowed && _branchGuard is not null && AccessScopePolicy.IsBranchAllowable(permission))
        {
            var branches = await _branchGuard.AuthorizedBranchIdsAsync(permission, ct);
            allowed = branches is null || branches.Count > 0;
        }
        return allowed ? null
            : Fail<T>("delivery.forbidden", "The current user does not have permission to perform this delivery operation.", 403);
    }

    /// <summary>Any-of guard (settings read: store.manage OR orders.view).</summary>
    private async Task<DeliveryResult<T>?> GuardAnyAsync<T>(
        string[] permissions, CancellationToken ct, bool fresh = false)
    {
        if (ActorId is null || _permissions is null)
            return Fail<T>("delivery.forbidden", "The current user does not have permission to perform this delivery operation.", 403);
        foreach (var permission in permissions)
        {
            if (fresh ? await _permissions.HasFreshPermissionAsync(permission, ct)
                      : await _permissions.HasPermissionAsync(permission, ct)) return null;
            if (_branchGuard is not null && AccessScopePolicy.IsBranchAllowable(permission))
            {
                var branches = await _branchGuard.AuthorizedBranchIdsAsync(permission, ct);
                if (branches is null || branches.Count > 0) return null;
            }
        }
        return Fail<T>("delivery.forbidden", "The current user does not have permission to perform this delivery operation.", 403);
    }

    private async Task<DeliveryResult<T>?> GuardBranchAsync<T>(
        Guid branchId, string permission, bool fresh, CancellationToken ct)
        => _branchGuard is null
           || await _branchGuard.HasPermissionForBranchAsync(branchId, permission, fresh, ct)
            ? null
            : Fail<T>("delivery.forbidden", "The current user does not have permission to perform this delivery operation.", 403);

    private async Task<bool> IsTenantActiveAsync(Guid tenantId, CancellationToken ct)
    {
        if (_tenantStatus is null) return false;
        try { return await _tenantStatus.IsActiveAsync(tenantId, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    private async Task<(Guid TenantId, DeliveryResult<T>? Failure)> PreambleAsync<T>(
        string permission, bool fresh, CancellationToken ct)
    {
        if (await GuardAsync<T>(permission, fresh, ct) is { } denied) return (Guid.Empty, denied);
        if (CurrentTenantId is not { } tenantId)
            return (Guid.Empty, Fail<T>("tenant.required", "A resolved tenant is required.", 400));
        if (!await IsTenantActiveAsync(tenantId, ct))
            return (Guid.Empty, Fail<T>("delivery.tenant_suspended", "The tenant is not active; delivery operations are unavailable.", 403));
        return (tenantId, null);
    }

    /// <summary>MVP-18: tenant store.manage or branches.manage on THIS branch.</summary>
    private async Task<DeliveryResult<T>?> GuardBranchWriteAsync<T>(Guid branchId, CancellationToken ct)
    {
        if (_branchGuard is null) return null;
        if (await _branchGuard.HasTenantPermissionAsync(
                DeliveryPermissionNames.SettingsManage, fresh: true, ct)) return null;
        return await GuardBranchAsync<T>(branchId, DeliveryPermissionNames.BranchManage, fresh: true, ct);
    }

    private async Task<(Guid TenantId, DeliveryResult<T>? Failure)> PreambleAnyAsync<T>(
        string[] permissions, CancellationToken ct, bool fresh = false)
    {
        if (await GuardAnyAsync<T>(permissions, ct, fresh) is { } denied) return (Guid.Empty, denied);
        if (CurrentTenantId is not { } tenantId)
            return (Guid.Empty, Fail<T>("tenant.required", "A resolved tenant is required.", 400));
        if (!await IsTenantActiveAsync(tenantId, ct))
            return (Guid.Empty, Fail<T>("delivery.tenant_suspended", "The tenant is not active; delivery operations are unavailable.", 403));
        return (tenantId, null);
    }

    private async Task<ValidationFailure?> FirstValidationErrorAsync<TRequest>(
        IValidator<TRequest> validator, TRequest request, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (validation.IsValid) return null;
        // OB-09: detail stays the FIRST message (existing clients and
        // tests unchanged); every failure also rides along as a field
        // error so a form can mark all bad fields in one round-trip.
        // Identical field+message pairs are de-duplicated and the list
        // is capped — a pathological payload cannot bloat the envelope.
        var fieldErrors = validation.Errors
            .Select(e => new DeliveryFieldError(JsonFieldPath(e.PropertyName), e.ErrorMessage))
            .Distinct()
            .Take(50)
            .ToArray();
        return new ValidationFailure(validation.Errors[0].ErrorMessage, fieldErrors);
    }

    /// <summary>OB-09: FluentValidation property path ("Address.City",
    /// "Items[0].Price") to the JSON field path the client sent
    /// ("address.city", "items[0].price"). Only the caller's own input
    /// field names are ever named — no internal/existence leakage.</summary>
    private static string JsonFieldPath(string? propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName)) return "";
        var parts = propertyName.Split('.');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var bracket = part.IndexOf('[');
            var head = bracket >= 0 ? part[..bracket] : part;
            var tail = bracket >= 0 ? part[bracket..] : "";
            if (head.Length > 0)
                head = char.ToLowerInvariant(head[0]) + head[1..];
            parts[i] = head + tail;
        }
        return string.Join(".", parts);
    }

    private async Task<DeliveryResult<T>?> TrySaveAsync<T>(CancellationToken ct)
    {
        try { await _db.SaveChangesAsync(ct); return null; }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return Fail<T>("delivery.concurrency_conflict",
                "The delivery record was changed by someone else; reload and retry.", 409);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // M3: load-or-create first-write race (settings row, delivery
            // job): a concurrent writer inserted the unique row first.
            // Answer the concurrency result — never a 500; the retry
            // loads the winner's row and proceeds.
            _db.ChangeTracker.Clear();
            return Fail<T>("delivery.concurrency_conflict",
                "The delivery record was changed by someone else; reload and retry.", 409);
        }
    }

    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            // PostgreSQL SQLSTATE 23505 (read reflectively: Delivery takes
            // no Npgsql reference of its own) / SQLite UNIQUE constraint.
            if (current.GetType().GetProperty("SqlState")?.GetValue(current) is "23505")
                return true;
            if (current.Message.Contains("UNIQUE constraint failed", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    // -- Shared shape rules (former Store delivery-settings helpers) --------

    internal static string? ValidateMoney(decimal value, string fieldLabel)
    {
        if (value < 0 || value > 9_999_999_999_999_999.99m)
            return $"The {fieldLabel} must be between zero and the supported maximum.";
        if (decimal.Round(value, 2) != value)
            return $"The {fieldLabel} must have at most two decimal places.";
        return null;
    }

    internal static string? NormalizeAreaType(string? areaType)
    {
        if (string.IsNullOrWhiteSpace(areaType)) return DeliveryAreaTypes.Radius;
        var clean = areaType.Trim().ToLowerInvariant();
        return clean is DeliveryAreaTypes.Radius or DeliveryAreaTypes.Polygon ? clean : null;
    }

    /// <summary>Default distinct-vertex cap for a delivery polygon
    /// (platform-configurable via Delivery:MaxZonePolygonPoints, returned
    /// by the zones API so the editor mirrors the same rule): the ring is
    /// republished on the public profile and Contains is O(n) per quote,
    /// so an unbounded ring is a payload/perf liability. 100 corners is
    /// far beyond any hand-drawn service area. Rings stored before the
    /// cap (up to the former 200) are grandfathered: they may be saved
    /// unchanged or shrunk, never grown past their stored size.</summary>
    internal const int DefaultMaxPolygonPoints = 100;

    internal static string? ValidatePolygon(IReadOnlyList<GeoPointDto>? polygon,
        int maxDistinctPoints = DefaultMaxPolygonPoints, int grandfatheredDistinct = 0)
        => GeoPolygon.Validate(polygon, maxDistinctPoints, grandfatheredDistinct);

    internal static string SerializePolygon(IReadOnlyList<GeoPointDto> polygon)
        => JsonSerializer.Serialize(polygon);

    internal static IReadOnlyList<GeoPointDto>? ParsePolygon(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<List<GeoPointDto>>(json); }
        catch (JsonException) { return null; }
    }

    // -- Settings -----------------------------------------------------------

    /// <summary>Settings DTO: enabled/fee from the settings row, geometry
    /// echo derived from the legacy-origin zone (else first active zone,
    /// else the frozen legacy columns when the branch has no zones), and
    /// the full zone list. Zones are the truth; the echo exists for
    /// consumers built on the single-area contract.</summary>
    private static BranchDeliverySettingsDto ToSettingsDto(
        Guid branchId, BranchDeliverySettings? row, DeliveryBranchFactsDto? branch,
        IReadOnlyList<DeliveryZone>? zones = null)
    {
        // Echo only a LIVE area: an inactive legacy zone must not publish
        // its geometry as if it still served customers.
        var echo = zones?.FirstOrDefault(z => z.IsLegacyOrigin && z.IsActive)
                   ?? zones?.FirstOrDefault(z => z.IsActive);
        var (radius, areaType, polygon) = echo is not null
            ? echo.ShapeType == DeliveryZoneShapeTypes.Polygon
                ? ((decimal?)null, DeliveryAreaTypes.Polygon, ParsePolygon(echo.PolygonJson))
                : (echo.RadiusKm, DeliveryAreaTypes.Radius, ParsePolygon(row?.PolygonJson))
            : zones is { Count: > 0 }
                // Zones exist but none active: no area is live — the echo
                // must not resurrect the frozen legacy geometry.
                ? ((decimal?)null, DeliveryAreaTypes.Radius, (IReadOnlyList<GeoPointDto>?)null)
                : (row?.RadiusKm, row?.AreaType ?? DeliveryAreaTypes.Radius,
                   ParsePolygon(row?.PolygonJson));
        return new BranchDeliverySettingsDto(branchId, row?.Enabled ?? false,
            row?.FeeAmount ?? 0m, radius, areaType, polygon,
            branch?.Latitude, branch?.Longitude, row?.ConcurrencyStamp ?? Guid.Empty,
            zones?.Select(ToZoneDto).ToArray());
    }

    private Task<BranchDeliverySettings?> SettingsRowAsync(Guid tenantId, Guid branchId, bool tracking, CancellationToken ct)
    {
        var q = _db.BranchSettings.IgnoreQueryFilters();
        if (!tracking) q = q.AsNoTracking();
        return q.FirstOrDefaultAsync(x => x.TenantId == tenantId && x.BranchId == branchId, ct);
    }

    public async Task<DeliveryResult<BranchDeliverySettingsDto>> GetSettingsAsync(
        Guid branchId, CancellationToken ct = default)
    {
        // M2: settings READ admits store.manage OR orders.view (the
        // board audience must see the fee/area it works under); writes
        // stay fresh store.manage in UpdateSettingsAsync.
        var (tenantId, failure) = await PreambleAnyAsync<BranchDeliverySettingsDto>(
            new[] { DeliveryPermissionNames.SettingsManage, DeliveryPermissionNames.BoardView }, ct);
        if (failure is not null) return failure;
        var branch = _branches is null ? null : await _branches.GetBranchAsync(tenantId, branchId, ct);
        if (branch is null) return Fail<BranchDeliverySettingsDto>("delivery.not_found", "Branch was not found.", 404);
        if (_branchGuard is not null
            && !await _branchGuard.HasTenantPermissionAsync(DeliveryPermissionNames.SettingsManage, fresh: false, ct)
            && await GuardBranchAsync<BranchDeliverySettingsDto>(branchId, DeliveryPermissionNames.BoardView, fresh: false, ct) is { } branchGuard)
            return branchGuard;
        var row = await SettingsRowAsync(tenantId, branchId, tracking: false, ct);
        var zones = await ZoneRowsAsync(tenantId, branchId, tracking: false, ct);
        return DeliveryResult<BranchDeliverySettingsDto>.Success(ToSettingsDto(branchId, row, branch, zones));
    }

    public async Task<DeliveryResult<BranchDeliverySettingsDto>> UpdateSettingsAsync(
        Guid branchId, UpdateDeliverySettingsRequest request, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAnyAsync<BranchDeliverySettingsDto>(
            new[] { DeliveryPermissionNames.SettingsManage, DeliveryPermissionNames.BranchManage }, ct, fresh: true);
        if (failure is not null) return failure;
        if (await GuardBranchWriteAsync<BranchDeliverySettingsDto>(branchId, ct) is { } writeGuard)
            return writeGuard;
        if (request is null)
            return Fail<BranchDeliverySettingsDto>("delivery.validation", "Delivery settings are required.");
        var branch = _branches is null ? null : await _branches.GetBranchAsync(tenantId, branchId, ct);
        if (branch is null) return Fail<BranchDeliverySettingsDto>("delivery.not_found", "Branch was not found.", 404);
        var row = await SettingsRowAsync(tenantId, branchId, tracking: true, ct);
        var areaType = NormalizeAreaType(request.DeliveryAreaType)!;
        var effectivePolygon = request.DeliveryPolygon ?? ParsePolygon(row?.PolygonJson);
        if (areaType == DeliveryAreaTypes.Polygon && effectivePolygon is null)
            return Fail<BranchDeliverySettingsDto>("delivery.validation",
                "A polygon delivery area requires a polygon: draw the area or switch the area type back to radius.");
        var effectivePolygonJson = effectivePolygon is null ? null : SerializePolygon(effectivePolygon);
        var zones = await ZoneRowsAsync(tenantId, branchId, tracking: true, ct);
        var legacyZone = zones.FirstOrDefault(z => z.IsLegacyOrigin);
        // The geometry echo the settings page sends back unchanged on a
        // fee/enabled save (active legacy zone, else first active zone,
        // else empty when zones exist but none is on).
        var echoZone = zones.FirstOrDefault(z => z.IsLegacyOrigin && z.IsActive)
                       ?? zones.FirstOrDefault(z => z.IsActive);
        var echoAreaType = echoZone is null ? DeliveryAreaTypes.Radius
            : echoZone.ShapeType == DeliveryZoneShapeTypes.Polygon
                ? DeliveryAreaTypes.Polygon : DeliveryAreaTypes.Radius;
        var echoRadius = echoZone?.ShapeType == DeliveryZoneShapeTypes.Circle
            ? echoZone.RadiusKm : null;
        var echoPolygonJson = echoZone is null ? null
            : echoZone.ShapeType == DeliveryZoneShapeTypes.Polygon
                ? echoZone.PolygonJson : row?.PolygonJson;
        // Compare parsed points, not JSON text: decimal formatting
        // (31.50 vs 31.5) must not turn an echo into a geometry edit.
        var echoPolygon = ParsePolygon(echoPolygonJson);
        var polygonIsEcho = effectivePolygon is null
            ? echoPolygon is null
            : echoPolygon is not null && effectivePolygon.SequenceEqual(echoPolygon);
        var geometryIsEcho = zones.Count > 0
            && areaType == echoAreaType
            && request.DeliveryRadiusKm == echoRadius
            && polygonIsEcho;
        // An echoed ring is already stored: never re-validate it here (a
        // grandfathered ring must not block a fee save). A changed ring
        // grandfathers against the CURRENT legacy zone it edits — never
        // the frozen settings-row columns, which keep the pre-shrink
        // size and would let a shrunk ring regrow past the cap. Only
        // when no zone exists yet is the row itself the current
        // geometry (an unmigrated branch echoing its stored ring).
        var grandfatheredDistinct = legacyZone is not null
            ? ParsePolygon(legacyZone.PolygonJson)?.Distinct().Count() ?? 0
            : zones.Count == 0
                ? ParsePolygon(row?.PolygonJson)?.Distinct().Count() ?? 0
                : 0;
        // Cap BEFORE shape (2026-12-16): the settings validator below
        // shape-checks the ring with its own size grandfathered (it
        // cannot know the stored ring or the configured cap), so an
        // oversize self-crossing ring would otherwise be refused for
        // crossing — after paying the O(n^2) intersection check — and
        // never reach the service cap check under it. Refuse a supplied
        // non-echo ring over max(cap, grandfathered) here first, with
        // GeoPolygon.Validate's own cap wording; an echoed stored ring
        // stays exempt (fee save), and full shape validation still
        // runs in the validator + the ValidatePolygon leg below.
        if (request.DeliveryPolygon is { } suppliedPolygon && !polygonIsEcho)
        {
            var distinctCap = Math.Max(MaxPolygonPoints, grandfatheredDistinct);
            if (suppliedPolygon.Distinct().Count() > distinctCap
                || suppliedPolygon.Count > distinctCap + 1)
                return Fail<BranchDeliverySettingsDto>("delivery.validation",
                    $"A delivery area can have at most {MaxPolygonPoints} corners. Please draw it again with fewer corners.");
        }
        if (await FirstValidationErrorAsync(_settingsValidator, request, ct) is { } validation)
            return Fail<BranchDeliverySettingsDto>("delivery.validation", validation);
        // D-03: a stale settings editor must not silently overwrite.
        if (request.ExpectedConcurrencyStamp is { } expectedSettings
            && expectedSettings != (row?.ConcurrencyStamp ?? Guid.Empty))
            return Fail<BranchDeliverySettingsDto>("delivery.concurrency_conflict",
                "The delivery settings were changed by someone else; reload and retry.", 409);
        if (!geometryIsEcho
            && areaType == DeliveryAreaTypes.Polygon && effectivePolygon is not null
            && ValidatePolygon(effectivePolygon, MaxPolygonPoints, grandfatheredDistinct)
                is { } polygonProblem)
            return Fail<BranchDeliverySettingsDto>("delivery.validation", polygonProblem);

        // Entitlement leg (former channels operation): only an enable flip
        // is checked; disabling is always allowed and an already-enabled
        // branch keeps its configuration through entitlement loss.
        var currentlyEnabled = row?.Enabled ?? false;
        if (request.Enabled && !currentlyEnabled)
        {
            var entitled = false;
            if (_entitlements is not null)
            {
                try { entitled = await _entitlements.HasDeliveryEntitlementAsync(tenantId, ct); }
                catch (Exception) when (!ct.IsCancellationRequested) { entitled = false; }
            }
            if (!entitled)
                return Fail<BranchDeliverySettingsDto>("delivery.channel_not_entitled",
                    "The tenant's plan does not include the delivery channel.", 403);
        }

        if (branch.IsStoreClosed)
            return Fail<BranchDeliverySettingsDto>("delivery.invalid_transition",
                "The store is Closed; its branches can no longer be changed.", 409);
        if (branch.IsBranchClosed)
            return Fail<BranchDeliverySettingsDto>("delivery.invalid_transition",
                "A Closed branch's delivery settings can no longer be changed.", 409);

        // Geometry sync rule: the settings geometry fields edit ONLY the
        // legacy-origin zone (created on first setup when the branch has
        // no zones — the pre-zones editor path), and only when they
        // actually change the geometry. An echo-identical save (the
        // settings page's fee/enabled save) never reactivates, deletes
        // or rewrites a saved area; with zones but no legacy zone,
        // geometry params are ignored (zone endpoints own them).
        var syncGeometry = (legacyZone is not null || zones.Count == 0)
                           && !geometryIsEcho;
        var geometryConfigured = areaType == DeliveryAreaTypes.Polygon
            || request.DeliveryRadiusKm is not null;
        // OB-06/OB-07 keep-complete on an OPEN branch (Draft/Suspended
        // configuration stays unrestricted; activation names the same
        // legs): delivery may not be the last channel switched off,
        // may not run without a turned-on delivery area, and needs
        // cash on delivery. Suspend-first is the escape, mirroring
        // the Store guards. Coverage is judged on the state AFTER
        // this save: an active zone, or geometry this save sets (the
        // legacy editor path), or stored legacy geometry when the
        // branch has no zones at all.
        if (branch.IsBranchActive && !request.Enabled && currentlyEnabled
            && !branch.HasOtherChannel)
            return Fail<BranchDeliverySettingsDto>("delivery.incomplete",
                "Delivery is the only way customers can order from this open branch. Turn another way to order on first, or suspend the branch.", 409);
        if (branch.IsBranchActive && request.Enabled)
        {
            if (!branch.CashOnDeliveryEnabled)
                return Fail<BranchDeliverySettingsDto>("delivery.incomplete",
                    "Turn cash on delivery on before delivery — delivery customers pay cash when the order arrives.", 409);
            // Clearing the legacy geometry deletes the legacy zone in
            // this same save, so it cannot count as coverage-after.
            var coverageAfter = zones.Any(z => z.IsActive
                    && !(syncGeometry && !geometryConfigured && z.IsLegacyOrigin))
                || (geometryConfigured && (syncGeometry || zones.Count == 0));
            if (!coverageAfter)
                return Fail<BranchDeliverySettingsDto>("delivery.incomplete",
                    "Set a delivery area and turn it on before delivery can run on this open branch — without an area, nobody can order delivery. Draw an area or set how far you deliver.", 409);
        }
        // Radius cap (Delivery:MaxZoneRadiusMeters): the legacy settings
        // geometry writes the legacy-origin circle zone, so it obeys the
        // same cap as the zone endpoints — with the same grandfathering
        // against the CURRENT legacy zone, not the frozen settings row
        // (the row keeps the pre-shrink radius; grandfathering against
        // it would let a shrunk circle regrow past the cap). Only when
        // no zone exists yet is the row the current geometry. Echoing a
        // stored over-cap radius on a fee/enabled save stays allowed;
        // only a new/grown radius past max(cap, current stored) fails.
        if (syncGeometry && areaType == DeliveryAreaTypes.Radius
            && request.DeliveryRadiusKm is { } requestedRadius)
        {
            var storedRadiusKm = legacyZone is not null
                ? legacyZone.RadiusKm ?? 0m
                : zones.Count == 0 ? row?.RadiusKm ?? 0m : 0m;
            var radiusCapKm = Math.Max(_options.EffectiveMaxZoneRadiusKm, storedRadiusKm);
            if (requestedRadius > radiusCapKm)
                return Fail<BranchDeliverySettingsDto>("delivery.validation",
                    $"The delivery radius must be a positive number of kilometres up to {radiusCapKm.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} with at most two decimal places.");
        }
        // Creating the first area through this legacy path counts against
        // delivery.max_zones_per_branch exactly like the zone endpoint
        // (absent = 0 = no new areas). Echoing geometry already stored on
        // the row (a branch the backfill had nothing to migrate) is not a
        // new area and stays allowed.
        var storedPolygon = ParsePolygon(row?.PolygonJson);
        var geometryIsNew = geometryConfigured
            && (row is null || areaType != row.AreaType
                || request.DeliveryRadiusKm != row.RadiusKm
                || (effectivePolygon is null) != (storedPolygon is null)
                || (effectivePolygon is not null && storedPolygon is not null
                    && !effectivePolygon.SequenceEqual(storedPolygon)));
        if (zones.Count == 0 && geometryIsNew)
        {
            var limit = await ZoneLimitAsync(tenantId, ct);
            if (!limit.Unlimited && limit.Limit < 1)
                return Fail<BranchDeliverySettingsDto>("delivery.zone_limit_reached",
                    limit.Configured
                        ? "Your plan allows 0 delivery area(s) for each branch. Upgrade your plan to add a delivery area."
                        : "Your plan does not include delivery areas yet. Please upgrade your plan to add a delivery area.",
                    409);
        }
        // J-10 (review L P2): creating the first area through this legacy
        // path is a zone-count change, so it runs inside the SAME
        // per-branch advisory lock CreateZoneAsync takes, with the limit
        // re-resolved and the zone count re-read inside the lock.
        // Outside it, a legacy save racing a zone create (or another
        // legacy save) could exceed delivery.max_zones_per_branch by one
        // or create two legacy zones. A zone that appeared while queued
        // means the geometry decision above was made on stale state:
        // refuse as a concurrency conflict so the caller reloads (with
        // zones present, geometry belongs to the zone endpoints).
        var creatingLegacyZone = zones.Count == 0 && syncGeometry && geometryConfigured;
        if (!creatingLegacyZone) return await SaveSettingsAsync();
        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            await TakeZoneLockAsync(tenantId, branchId, ct);
            var used = await _db.Zones.IgnoreQueryFilters().AsNoTracking()
                .CountAsync(x => x.TenantId == tenantId && x.BranchId == branchId, ct);
            if (used > 0)
            {
                await tx.RollbackAsync(ct);
                return Fail<BranchDeliverySettingsDto>("delivery.concurrency_conflict",
                    "A delivery area was just added for this branch; reload and retry.", 409);
            }
            if (geometryIsNew)
            {
                var limit = await ZoneLimitAsync(tenantId, ct);
                if (!limit.Unlimited && limit.Limit < 1)
                {
                    await tx.RollbackAsync(ct);
                    return Fail<BranchDeliverySettingsDto>("delivery.zone_limit_reached",
                        limit.Configured
                            ? "Your plan allows 0 delivery area(s) for each branch. Upgrade your plan to add a delivery area."
                            : "Your plan does not include delivery areas yet. Please upgrade your plan to add a delivery area.",
                        409);
                }
            }
            var result = await SaveSettingsAsync();
            if (result.IsSuccess) await tx.CommitAsync(ct);
            else await tx.RollbackAsync(ct);
            return result;
        });

        async Task<DeliveryResult<BranchDeliverySettingsDto>> SaveSettingsAsync()
        {
            if (row is not null
                && request.Enabled == row.Enabled
                && request.DeliveryFeeAmount == row.FeeAmount
                && (!syncGeometry
                    || (request.DeliveryRadiusKm == row.RadiusKm
                        && areaType == row.AreaType
                        && effectivePolygonJson == row.PolygonJson)))
                return DeliveryResult<BranchDeliverySettingsDto>.Success(
                    ToSettingsDto(branchId, row, branch, zones));

            if (row is null)
            {
                row = new BranchDeliverySettings
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, BranchId = branchId,
                    CreatedAtUtc = UtcNow, CreatedBy = ActorId
                };
                _db.BranchSettings.Add(row);
            }
            row.Enabled = request.Enabled;
            row.FeeAmount = request.DeliveryFeeAmount;
            if (syncGeometry)
            {
                // Legacy columns mirror the legacy zone (frozen record /
                // rollback); eligibility reads zones once any zone exists.
                row.RadiusKm = request.DeliveryRadiusKm;
                row.AreaType = areaType;
                row.PolygonJson = effectivePolygonJson;
                if (geometryConfigured)
                {
                    legacyZone ??= new DeliveryZone
                    {
                        Id = Guid.NewGuid(), TenantId = tenantId, BranchId = branchId,
                        Name = "Delivery area", IsActive = true, IsLegacyOrigin = true,
                        CreatedAtUtc = UtcNow, CreatedBy = ActorId
                    };
                    if (legacyZone.Id != Guid.Empty && !zones.Contains(legacyZone))
                    {
                        _db.Zones.Add(legacyZone);
                        zones.Add(legacyZone);
                    }
                    legacyZone.ShapeType = areaType == DeliveryAreaTypes.Polygon
                        ? DeliveryZoneShapeTypes.Polygon : DeliveryZoneShapeTypes.Circle;
                    legacyZone.PolygonJson = areaType == DeliveryAreaTypes.Polygon
                        ? effectivePolygonJson : null;
                    legacyZone.RadiusKm = areaType == DeliveryAreaTypes.Polygon
                        ? null : request.DeliveryRadiusKm;
                    legacyZone.IsActive = true;
                    legacyZone.UpdatedAtUtc = UtcNow;
                    legacyZone.UpdatedBy = ActorId;
                    legacyZone.ConcurrencyStamp = Guid.NewGuid();
                }
                else if (legacyZone is not null)
                {
                    _db.Zones.Remove(legacyZone);
                    zones.Remove(legacyZone);
                }
            }
            row.UpdatedAtUtc = UtcNow;
            row.UpdatedBy = ActorId;
            row.ConcurrencyStamp = Guid.NewGuid();
            StageAudit(tenantId, branchId, "branch.delivery_settings_updated", "branch", branchId, null);
            if (await TrySaveAsync<BranchDeliverySettingsDto>(ct) is { } conflict) return conflict;
            _logger?.LogInformation("Delivery settings updated for branch {BranchId} of tenant {TenantId}.", branchId, tenantId);
            return DeliveryResult<BranchDeliverySettingsDto>.Success(
                ToSettingsDto(branchId, row, branch, zones));
        }
    }

    public async Task<BranchDeliverySettingsDto?> GetSettingsForBranchSystemAsync(
        Guid tenantId, Guid branchId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var branch = _branches is null ? null : await _branches.GetBranchAsync(tenantId, branchId, ct);
        if (branch is null) return null;
        var row = await SettingsRowAsync(tenantId, branchId, tracking: false, ct);
        var zones = await ZoneRowsAsync(tenantId, branchId, tracking: false, ct);
        return ToSettingsDto(branchId, row, branch, zones);
    }

    public async Task<IReadOnlyDictionary<Guid, BranchDeliverySettingsDto>> GetSettingsForBranchesSystemAsync(
        Guid tenantId, IReadOnlyList<Guid> branchIds, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var result = new Dictionary<Guid, BranchDeliverySettingsDto>();
        if (branchIds.Count == 0) return result;
        var rows = await _db.BranchSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && branchIds.Contains(x.BranchId))
            .ToListAsync(ct);
        var byBranch = rows.ToDictionary(x => x.BranchId);
        // M6: one batch branch-facts query for the whole set — no
        // per-branch port round-trip.
        var branches = _branches is null
            ? new Dictionary<Guid, DeliveryBranchFactsDto>()
            : (await _branches.GetBranchesAsync(tenantId, branchIds, ct))
                .ToDictionary(b => b.BranchId);
        var zoneRows = await _db.Zones.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && branchIds.Contains(x.BranchId))
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var zonesByBranch = zoneRows.GroupBy(x => x.BranchId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<DeliveryZone>)g.ToArray());
        foreach (var branchId in branchIds.Distinct())
        {
            if (!branches.TryGetValue(branchId, out var branch)) continue;
            result[branchId] = ToSettingsDto(branchId,
                byBranch.TryGetValue(branchId, out var row) ? row : null, branch,
                zonesByBranch.TryGetValue(branchId, out var branchZones)
                    ? branchZones : Array.Empty<DeliveryZone>());
        }
        return result;
    }

    // -- Quote / check ------------------------------------------------------

    public async Task<DeliveryQuoteDto> QuoteAsync(Guid tenantId, Guid branchId,
        decimal? latitude, decimal? longitude, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var branch = _branches is null ? null : await _branches.GetBranchAsync(tenantId, branchId, ct);
        if (branch is null)
            return new DeliveryQuoteDto(false, "branch_not_found", "Branch was not found.", 0m, null, false);
        var row = await SettingsRowAsync(tenantId, branchId, tracking: false, ct);
        var zones = await ZoneRowsAsync(tenantId, branchId, tracking: false, ct);
        var settings = ToSettingsDto(branchId, row, branch, zones);
        var hasZones = zones.Count > 0;
        var hasActiveZone = zones.Any(z => z.IsActive);
        // One pinRequired rule (L12-03): true only when an ACTIVE area
        // exists for a pin to match, whatever the verdict leg below —
        // never ask for a pin when no area could accept it.
        // The legacy area is judged by its OWN mode: polygon mode
        // needs a ring of at least 3 points — a malformed legacy ring
        // (< 3, or unparseable to null) is NO area and must fail
        // closed below, never fall through to a stale radius saved
        // from before the mode switch (the radius is preserved on
        // switch by design, so it is not evidence of a live area).
        var hasLegacyArea = !hasZones
            && (settings.DeliveryAreaType == DeliveryAreaTypes.Polygon
                ? settings.DeliveryPolygon is { Count: >= 3 }
                : settings.DeliveryRadiusKm is not null);
        var pinRequired = hasActiveZone || hasLegacyArea;

        double? distance = null;
        if (latitude is { } customerLat && longitude is { } customerLon
            && branch.Latitude is { } branchLat && branch.Longitude is { } branchLon)
            distance = GeoDistance.DistanceKm(branchLat, branchLon, customerLat, customerLon);
        decimal? distanceKm = distance is { } d
            ? decimal.Round((decimal)d, 2, MidpointRounding.AwayFromZero)
            : null;

        if (!settings.Enabled)
            return new DeliveryQuoteDto(false, "delivery_disabled",
                "Delivery is not enabled for this branch.", settings.DeliveryFeeAmount, distanceKm, pinRequired);
        var entitled = false;
        if (_entitlements is not null)
        {
            try { entitled = await _entitlements.HasDeliveryEntitlementAsync(tenantId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { entitled = false; }
        }
        if (!entitled)
            return new DeliveryQuoteDto(false, "delivery_not_entitled",
                "The tenant's plan does not include the delivery channel.", settings.DeliveryFeeAmount, distanceKm, pinRequired);
        // E-03: cash on delivery is the ONLY delivery payment (D-149).
        // COD off makes delivery ineligible here — the same verdict
        // placement enforces — never advertised into a refusal loop.
        if (!branch.CashOnDeliveryEnabled)
            return new DeliveryQuoteDto(false, "cash_on_delivery_off",
                "This shop does not take cash on delivery, so delivery orders cannot be placed. Choose pickup or call the shop.",
                settings.DeliveryFeeAmount, distanceKm, pinRequired);

        // Delivery-channel pause (2027-01-02): the quote verdict
        // matches placement — paused is its own plain reason, never
        // an advertised fee into a refusal.
        if (branch.DeliveryPaused)
            return new DeliveryQuoteDto(false, "delivery_paused",
                "Delivery is paused at this branch. Pickup is available.",
                settings.DeliveryFeeAmount, distanceKm, pinRequired);

        // Zones are the geometry truth once any zone exists: inside ANY
        // active zone = eligible (edge = inside), matched zone reported
        // for the order snapshot. Zones exist but none active fails
        // closed with its own plain reason (the customer's pin is not
        // the problem) — the frozen legacy geometry is never
        // resurrected. No zones and no legacy geometry also fails
        // closed below (E-04): there is no address-only/unlimited mode.
        if (hasZones)
        {
            if (!hasActiveZone)
                return new DeliveryQuoteDto(false, "no_delivery_area",
                    "This shop is not delivering right now — no delivery area is turned on. Choose pickup or call the shop.",
                    settings.DeliveryFeeAmount, distanceKm, false);
            if (latitude is null || longitude is null)
                return new DeliveryQuoteDto(false, "pin_required",
                    "A delivery location is required for this branch.",
                    settings.DeliveryFeeAmount, distanceKm, true);
            var matched = MatchZone(zones, branch, latitude.Value, longitude.Value);
            if (matched is null)
                return new DeliveryQuoteDto(false, "out_of_area",
                    "The delivery address is outside this branch's delivery area.",
                    settings.DeliveryFeeAmount, distanceKm, true);
            return new DeliveryQuoteDto(true, "available",
                "Delivery is available for this location.",
                settings.DeliveryFeeAmount, distanceKm, true,
                matched.Id, matched.Name);
        }
        if (settings.DeliveryAreaType == DeliveryAreaTypes.Polygon
            && settings.DeliveryPolygon is { Count: >= 3 })
        {
            if (latitude is null || longitude is null)
                return new DeliveryQuoteDto(false, "pin_required",
                    "A delivery location is required for this branch.", settings.DeliveryFeeAmount, distanceKm, true);
            if (!GeoPolygon.Contains(settings.DeliveryPolygon, latitude.Value, longitude.Value))
                return new DeliveryQuoteDto(false, "out_of_area",
                    "The delivery address is outside this branch's delivery area.", settings.DeliveryFeeAmount, distanceKm, true);
        }
        else if (settings.DeliveryAreaType != DeliveryAreaTypes.Polygon
            && settings.DeliveryRadiusKm is { } radius)
        {
            if (latitude is null || longitude is null)
                return new DeliveryQuoteDto(false, "pin_required",
                    "A delivery location is required for this branch.", settings.DeliveryFeeAmount, distanceKm, true);
            if (distance is null || distance.Value > (double)radius)
                return new DeliveryQuoteDto(false, "out_of_area",
                    "The delivery address is outside this branch's delivery area.", settings.DeliveryFeeAmount, distanceKm, true);
        }
        else
        {
            // E-04/OB-06 fail closed: delivery enabled with no live
            // area (never set up, the last zone deleted, or a
            // malformed legacy polygon ring with only a stale radius
            // behind it) must not silently become delivery
            // everywhere at the flat fee.
            return new DeliveryQuoteDto(false, "no_delivery_area",
                "This shop is not delivering right now — no delivery area is set up. Choose pickup or call the shop.",
                settings.DeliveryFeeAmount, distanceKm, false);
        }
        return new DeliveryQuoteDto(true, "available", "Delivery is available for this location.",
            settings.DeliveryFeeAmount, distanceKm, pinRequired);
    }

    public async Task<DeliveryResult<DeliveryQuoteDto>> CheckAsync(
        Guid branchId, DeliveryCheckRequest request, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAsync<DeliveryQuoteDto>(
            DeliveryPermissionNames.BoardView, fresh: false, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<DeliveryQuoteDto>("delivery.validation", "A delivery check is required.");
        if (await FirstValidationErrorAsync(_checkValidator, request, ct) is { } validation)
            return Fail<DeliveryQuoteDto>("delivery.validation", validation);
        if (await GuardBranchAsync<DeliveryQuoteDto>(branchId, DeliveryPermissionNames.BoardView, fresh: false, ct) is { } branchGuard)
            return branchGuard;
        var quote = await QuoteAsync(tenantId, branchId, request.Latitude, request.Longitude, ct);
        if (quote.ReasonCode == "branch_not_found")
            return Fail<DeliveryQuoteDto>("delivery.not_found", "Branch was not found.", 404);
        return DeliveryResult<DeliveryQuoteDto>.Success(quote);
    }

    // -- Jobs ---------------------------------------------------------------

    private static DeliveryJobDto ToJobDto(DeliveryJob job) => new(
        job.OrderId, job.BranchId, job.Status,
        job.AssignedRiderUserId, job.AssignedRiderAtUtc, job.AssignedRiderByUserId,
        job.DispatchedAtUtc, job.DeliveredAtUtc,
        job.CreatedAtUtc, job.UpdatedAtUtc, job.ConcurrencyStamp,
        IsVoid: job.IsVoid);

    private static DeliveryJobDto SyntheticJobDto(DeliveryOrderFactsDto order) => new(
        order.OrderId, order.BranchId, DeliveryStatus.AwaitingDispatch,
        null, null, null, null, null, order.CreatedAtUtc, null, Guid.Empty,
        IsVoid: order.OrderStatus is "Cancelled" or "Rejected",
        IsSynthetic: true);

    private Task<DeliveryJob?> JobRowAsync(Guid tenantId, Guid orderId, bool tracking, CancellationToken ct)
    {
        var q = _db.Jobs.IgnoreQueryFilters();
        if (!tracking) q = q.AsNoTracking();
        return q.FirstOrDefaultAsync(x => x.TenantId == tenantId && x.OrderId == orderId, ct);
    }

    public async Task EnsureJobAsync(Guid tenantId, Guid orderId, Guid branchId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        if (await JobRowAsync(tenantId, orderId, tracking: false, ct) is not null) return;
        _db.Jobs.Add(new DeliveryJob
        {
            Id = Guid.NewGuid(), TenantId = tenantId, OrderId = orderId, BranchId = branchId,
            Status = DeliveryStatus.AwaitingDispatch, CreatedAtUtc = UtcNow
        });
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            // Unique OrderId race: the winner's job is the job (idempotent).
            _db.ChangeTracker.Clear();
            if (await JobRowAsync(tenantId, orderId, tracking: false, ct) is null) throw;
        }
    }

    private async Task<DeliveryJob> LoadOrCreateJobAsync(DeliveryOrderFactsDto order, CancellationToken ct)
    {
        var job = await JobRowAsync(order.TenantId, order.OrderId, tracking: true, ct);
        if (job is not null) return job;
        job = new DeliveryJob
        {
            Id = Guid.NewGuid(), TenantId = order.TenantId, OrderId = order.OrderId,
            BranchId = order.BranchId, Status = DeliveryStatus.AwaitingDispatch, CreatedAtUtc = UtcNow
        };
        _db.Jobs.Add(job);
        return job;
    }

    public async Task<DeliveryResult<DeliveryJobDto>> AssignRiderAsync(
        Guid orderId, AssignDeliveryRiderRequest request, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAsync<DeliveryJobDto>(
            DeliveryPermissionNames.Update, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<DeliveryJobDto>("delivery.validation", "A rider assignment is required.");
        if (await FirstValidationErrorAsync(_assignValidator, request, ct) is { } assignValidation)
            return Fail<DeliveryJobDto>("delivery.validation", assignValidation);
        var order = _orders is null ? null : await _orders.GetOrderAsync(tenantId, orderId, ct);
        if (order is null) return Fail<DeliveryJobDto>("delivery.not_found", "The order was not found.", 404);
        if (await GuardBranchAsync<DeliveryJobDto>(order.BranchId, DeliveryPermissionNames.Update, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        if (order.OrderType != "Delivery")
            return Fail<DeliveryJobDto>("delivery.validation",
                "Only a delivery order can be assigned a rider.", 400);
        var job = await LoadOrCreateJobAsync(order, ct);
        if (request.ExpectedConcurrencyStamp is { } expectedAssign
            && job.ConcurrencyStamp != Guid.Empty && expectedAssign != job.ConcurrencyStamp)
        {
            _db.ChangeTracker.Clear();
            return Fail<DeliveryJobDto>("delivery.concurrency_conflict",
                "The delivery record was changed by someone else; reload and retry.", 409);
        }
        if (order.IsTerminal || job.IsVoid || job.Status == DeliveryStatus.Delivered)
        {
            _db.ChangeTracker.Clear();
            return Fail<DeliveryJobDto>("delivery.invalid_transition",
                "A rider cannot be assigned to an order that is already finished.", 409);
        }
        if (request.RiderUserId is { } riderId)
        {
            var isMember = false;
            if (_membership is not null)
            {
                try { isMember = await _membership.IsTenantMemberAsync(tenantId, riderId, ct); }
                catch (Exception) when (!ct.IsCancellationRequested) { isMember = false; }
            }
            if (!isMember)
            {
                _db.ChangeTracker.Clear();
                return Fail<DeliveryJobDto>("delivery.rider_not_member",
                    "The assigned rider is not a member of this tenant's staff.", 400);
            }
            // MVP-10: the rider must be able to work delivery at this
            // branch — a kitchen-only job at another branch is refused.
            var eligible = false;
            try { eligible = await _membership!.IsEligibleRiderAsync(tenantId, order.BranchId, riderId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { eligible = false; }
            if (!eligible)
            {
                _db.ChangeTracker.Clear();
                return Fail<DeliveryJobDto>("delivery.rider_not_eligible",
                    "That person cannot deliver for this branch. Choose someone who works at this branch.", 400);
            }
        }
        // D-02: every assignment change is append-only history.
        _db.AssignmentHistory.Add(new DeliveryAssignmentHistory
        {
            Id = Guid.NewGuid(), TenantId = tenantId, JobId = job.Id, OrderId = orderId,
            RiderUserId = request.RiderUserId,
            PreviousRiderUserId = job.AssignedRiderUserId,
            AssignedByUserId = ActorId, CreatedAtUtc = UtcNow
        });
        job.AssignedRiderUserId = request.RiderUserId;
        job.AssignedRiderAtUtc = request.RiderUserId is null ? null : UtcNow;
        job.AssignedRiderByUserId = request.RiderUserId is null ? null : ActorId;
        job.UpdatedAtUtc = UtcNow;
        job.ConcurrencyStamp = Guid.NewGuid();
        StageAudit(tenantId, order.BranchId, "delivery.rider_assigned", "order", orderId,
            request.RiderUserId?.ToString("N"));
        if (await TrySaveAsync<DeliveryJobDto>(ct) is { } conflict) return conflict;
        // MVP-15: rider-assigned staff inbox row (best-effort, post-commit).
        if (request.RiderUserId is not null && _notify is not null)
        {
            try { await _notify.RiderAssignedAsync(tenantId, orderId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { /* inbox never fails assignment */ }
        }
        return DeliveryResult<DeliveryJobDto>.Success(ToJobDto(job));
    }

    internal static bool IsTransitionAllowed(DeliveryStatus from, DeliveryStatus to) => (from, to) switch
    {
        (DeliveryStatus.AwaitingDispatch, DeliveryStatus.Dispatched) => true,
        (DeliveryStatus.AwaitingDispatch, DeliveryStatus.DeliveryFailed) => true,
        (DeliveryStatus.Dispatched, DeliveryStatus.Delivered) => true,
        (DeliveryStatus.Dispatched, DeliveryStatus.DeliveryFailed) => true,
        (DeliveryStatus.DeliveryFailed, DeliveryStatus.Dispatched) => true,
        _ => false
    };

    public async Task<DeliveryResult<DeliveryJobDto>> TransitionAsync(
        Guid orderId, DeliveryTransitionRequest request, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAsync<DeliveryJobDto>(
            DeliveryPermissionNames.Update, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<DeliveryJobDto>("delivery.validation", "A delivery transition is required.");
        var order = _orders is null ? null : await _orders.GetOrderAsync(tenantId, orderId, ct);
        if (order is null) return Fail<DeliveryJobDto>("delivery.not_found", "The order was not found.", 404);
        if (await GuardBranchAsync<DeliveryJobDto>(order.BranchId, DeliveryPermissionNames.Update, fresh: true, ct) is { } branchGuard)
            return branchGuard;
        if (order.OrderType != "Delivery")
            return Fail<DeliveryJobDto>("delivery.validation",
                "Only a delivery order has a delivery lifecycle.", 400);
        var job = await LoadOrCreateJobAsync(order, ct);
        if (request.ExpectedConcurrencyStamp is { } expected
            && job.ConcurrencyStamp != Guid.Empty && expected != job.ConcurrencyStamp)
        {
            _db.ChangeTracker.Clear();
            return Fail<DeliveryJobDto>("delivery.concurrency_conflict",
                "The delivery record was changed by someone else; reload and retry.", 409);
        }
        if (await FirstValidationErrorAsync(_transitionValidator, request, ct) is { } validation)
        {
            _db.ChangeTracker.Clear();
            return Fail<DeliveryJobDto>("delivery.validation", validation, 400);
        }
        // Delivery advances ONLY from Ready (former Orders rule); a void
        // (cancelled/rejected) job never advances (D-08).
        if (job.IsVoid || order.OrderStatus != "Ready" || !IsTransitionAllowed(job.Status, request.TargetStatus))
        {
            _db.ChangeTracker.Clear();
            return Fail<DeliveryJobDto>("delivery.invalid_transition",
                "Fulfillment cannot advance from its current state.", 409);
        }
        // Review R3 (M-1): Delivered requires the COD cash collected
        // (zero-total/already-paid counts as collected via the port).
        // Collect first, then mark delivered — the rider flow's combined
        // button already does this; the API now enforces it too. Q-14
        // (L6-08): the gate mirrors the Orders completion gate in every
        // composition — with Payments unwired the port answers not
        // collected (fail closed), exactly as the Orders bridge does,
        // so neither Delivered nor Complete can bypass COD collection.
        if (request.TargetStatus == DeliveryStatus.Delivered && _cod is not null
            && !await _cod.IsCodCollectedAsync(tenantId, orderId, ct))
        {
            _db.ChangeTracker.Clear();
            return Fail<DeliveryJobDto>("delivery.cod_not_collected",
                "Collect the cash on delivery before marking this order delivered.", 409);
        }
        var from = job.Status;
        job.Status = request.TargetStatus;
        if (request.TargetStatus == DeliveryStatus.Dispatched) job.DispatchedAtUtc = UtcNow;
        if (request.TargetStatus == DeliveryStatus.Delivered) job.DeliveredAtUtc = UtcNow;
        job.UpdatedAtUtc = UtcNow;
        job.ConcurrencyStamp = Guid.NewGuid();
        _db.History.Add(new DeliveryHistory
        {
            Id = Guid.NewGuid(), TenantId = tenantId, JobId = job.Id, OrderId = orderId,
            FromStatus = from, ToStatus = request.TargetStatus,
            Reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
            ActorUserId = ActorId, CreatedAtUtc = UtcNow
        });
        if (await TrySaveAsync<DeliveryJobDto>(ct) is { } conflict) return conflict;
        return DeliveryResult<DeliveryJobDto>.Success(ToJobDto(job));
    }

    public async Task<DeliveryResult<DeliveryOrderDetailDto>> GetJobAsync(
        Guid orderId, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAsync<DeliveryOrderDetailDto>(
            DeliveryPermissionNames.BoardView, fresh: false, ct);
        if (failure is not null) return failure;
        var order = _orders is null ? null : await _orders.GetOrderAsync(tenantId, orderId, ct);
        if (order is null || order.OrderType != "Delivery")
            return Fail<DeliveryOrderDetailDto>("delivery.not_found", "The order was not found.", 404);
        if (await GuardBranchAsync<DeliveryOrderDetailDto>(order.BranchId, DeliveryPermissionNames.BoardView, fresh: false, ct) is { } branchGuard)
            return branchGuard;
        var job = await JobRowAsync(tenantId, orderId, tracking: false, ct);
        var history = await GetHistoryAsync(tenantId, orderId, ct);
        var assignments = await _db.AssignmentHistory.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.OrderId == orderId)
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Select(x => new DeliveryAssignmentHistoryDto(x.Id, x.OrderId,
                x.RiderUserId, x.PreviousRiderUserId, x.AssignedByUserId, x.CreatedAtUtc))
            .ToListAsync(ct);
        return DeliveryResult<DeliveryOrderDetailDto>.Success(new DeliveryOrderDetailDto(
            job is null ? SyntheticJobDto(order) : ToJobDto(job), history, order, assignments));
    }

    public async Task<IReadOnlyDictionary<Guid, DeliveryJobDto>> GetJobsAsync(
        Guid tenantId, IReadOnlyList<Guid> orderIds, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        if (orderIds.Count == 0) return new Dictionary<Guid, DeliveryJobDto>();
        var rows = await _db.Jobs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && orderIds.Contains(x.OrderId))
            .ToListAsync(ct);
        return rows.ToDictionary(x => x.OrderId, ToJobDto);
    }

    public async Task<IReadOnlyList<DeliveryHistoryDto>> GetHistoryAsync(
        Guid tenantId, Guid orderId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var rows = await _db.History.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.OrderId == orderId)
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .ToListAsync(ct);
        return rows.Select(h => new DeliveryHistoryDto(
            h.Id, h.OrderId, h.FromStatus, h.ToStatus, h.Reason, h.ActorUserId, h.CreatedAtUtc)).ToArray();
    }

    public async Task<DeliveryResult<DeliveryBoardDto>> GetBoardAsync(
        Guid? branchId, DeliveryStatus? status, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAsync<DeliveryBoardDto>(
            DeliveryPermissionNames.BoardView, fresh: false, ct);
        if (failure is not null) return failure;
        var boardFacts = _orders is null
            ? new DeliveryBoardFactsDto(Array.Empty<DeliveryOrderFactsDto>(), 0, false)
            : await _orders.ListDeliveryOrdersAsync(tenantId, branchId, ct);
        var orders = boardFacts.Items;
        // D-153: branch-only holders board only their branches.
        var boardTotal = boardFacts.TotalActive;
        var boardTruncated = boardFacts.Truncated;
        if (_branchGuard is not null
            && await _branchGuard.AuthorizedBranchIdsAsync(DeliveryPermissionNames.BoardView, ct) is { } authorized)
        {
            orders = orders.Where(o => authorized.Contains(o.BranchId)).ToList();
            boardTotal = orders.Count;
            boardTruncated = false;
        }
        var jobs = await GetJobsAsync(tenantId, orders.Select(o => o.OrderId).ToArray(), ct);
        // D-07 heal-on-read: placement-time job creation is post-commit and
        // can fail; the board is where a missing job would strand dispatch,
        // so materialize missing jobs for boarded (non-cancelled) orders
        // here, bounded by the board facts cap. Heal failure never breaks
        // the board — the synthetic presentation remains the fallback.
        var missing = orders
            .Where(o => o.OrderStatus is not ("Cancelled" or "Rejected")
                        && !jobs.ContainsKey(o.OrderId))
            .Select(o => (o.OrderId, o.BranchId)).ToArray();
        if (missing.Length > 0)
        {
            try
            {
                await HealMissingJobsAsync(tenantId, missing, ct);
                jobs = await GetJobsAsync(tenantId, orders.Select(o => o.OrderId).ToArray(), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger?.LogWarning(ex,
                    "Delivery board heal failed for tenant {TenantId}; synthetic jobs presented.", tenantId);
            }
        }
        var items = new List<DeliveryBoardItemDto>();
        foreach (var order in orders)
        {
            // H2: cancelled/rejected orders never board (the facts reader
            // already excludes them; this keeps any other port honest).
            // Completed orders DO board — they carry the Delivered tab.
            if (order.OrderStatus is "Cancelled" or "Rejected") continue;
            var job = jobs.TryGetValue(order.OrderId, out var found) ? found : SyntheticJobDto(order);
            if (status is { } wanted && job.Status != wanted) continue;
            items.Add(new DeliveryBoardItemDto(order.OrderId, order.OrderNumber, order.BranchId,
                job.Status, order.OrderStatus, order.CustomerName, order.CustomerPhone,
                order.DeliveryAddress, order.DeliveryInstructions,
                order.DeliveryLatitude, order.DeliveryLongitude,
                order.Total, order.Currency, order.DeliveryCharge,
                job.AssignedRiderUserId, job.AssignedRiderAtUtc,
                job.DispatchedAtUtc, job.DeliveredAtUtc, order.CreatedAtUtc,
                job.ConcurrencyStamp, job.IsSynthetic, order.DeliveryZoneName));
        }
        return DeliveryResult<DeliveryBoardDto>.Success(
            new DeliveryBoardDto(items, boardTotal, boardTruncated));
    }

    public async Task OnOrderCancelledAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
    {
        // D-08: void the job so a cancelled/rejected order never presents
        // as live dispatch work. Rider cleared (history keeps who it was);
        // a Delivered job is a completed fact and stays untouched.
        using var _ = _rls?.EnterSystem();
        var job = await JobRowAsync(tenantId, orderId, tracking: true, ct);
        if (job is null || job.IsVoid || job.Status == DeliveryStatus.Delivered) return;
        if (job.AssignedRiderUserId is not null)
            _db.AssignmentHistory.Add(new DeliveryAssignmentHistory
            {
                Id = Guid.NewGuid(), TenantId = tenantId, JobId = job.Id, OrderId = orderId,
                RiderUserId = null, PreviousRiderUserId = job.AssignedRiderUserId,
                AssignedByUserId = ActorId, CreatedAtUtc = UtcNow
            });
        job.IsVoid = true;
        job.VoidedAtUtc = UtcNow;
        job.AssignedRiderUserId = null;
        job.AssignedRiderAtUtc = null;
        job.AssignedRiderByUserId = null;
        job.UpdatedAtUtc = UtcNow;
        job.ConcurrencyStamp = Guid.NewGuid();
        _db.History.Add(new DeliveryHistory
        {
            Id = Guid.NewGuid(), TenantId = tenantId, JobId = job.Id, OrderId = orderId,
            FromStatus = job.Status, ToStatus = job.Status,
            Reason = "Order cancelled or rejected; delivery job voided.",
            ActorUserId = ActorId, CreatedAtUtc = UtcNow
        });
        StageAudit(tenantId, job.BranchId, "delivery.job_voided", "order", orderId, null);
        await _db.SaveChangesAsync(ct);
    }

    public async Task<int> HealMissingJobsAsync(Guid tenantId,
        IReadOnlyList<(Guid OrderId, Guid BranchId)> orders, CancellationToken ct = default)
    {
        // D-07: placement-time job creation is post-commit; this sweep is
        // the reliable heal, invoked from the board read path (GetBoardAsync
        // heal-on-read) for every boarded order missing its job.
        using var _ = _rls?.EnterSystem();
        var created = 0;
        foreach (var (orderId, branchId) in orders)
        {
            if (await JobRowAsync(tenantId, orderId, tracking: false, ct) is not null) continue;
            _db.Jobs.Add(new DeliveryJob
            {
                Id = Guid.NewGuid(), TenantId = tenantId, OrderId = orderId,
                BranchId = branchId, Status = DeliveryStatus.AwaitingDispatch,
                CreatedAtUtc = UtcNow
            });
            try { await _db.SaveChangesAsync(ct); created++; }
            catch (DbUpdateException)
            {
                _db.ChangeTracker.Clear();
                if (await JobRowAsync(tenantId, orderId, tracking: false, ct) is null) throw;
            }
        }
        if (created > 0)
            _logger?.LogWarning(
                "Delivery heal sweep created {Count} missing job(s) for tenant {TenantId}.",
                created, tenantId);
        return created;
    }

    public async Task<bool> IsDeliveredAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var job = await JobRowAsync(tenantId, orderId, tracking: false, ct);
        return job?.Status == DeliveryStatus.Delivered;
    }

    private void StageAudit(Guid tenantId, Guid? branchId, string operation,
        string entityType, Guid entityId, string? reason)
    {
        _db.AuditLogs.Add(new DeliveryAuditLog
        {
            Id = Guid.NewGuid(), TenantId = tenantId, BranchId = branchId,
            Operation = operation, EntityType = entityType,
            EntityId = entityId.ToString("N"), ActorId = ActorId,
            Reason = string.IsNullOrWhiteSpace(reason) ? null
                : reason.Trim()[..Math.Min(500, reason.Trim().Length)],
            OccurredAtUtc = UtcNow
        });
    }
}
