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
public sealed class DeliveryService : IDeliveryService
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
    private readonly IRlsSystemScope? _rls;
    private readonly ILogger<DeliveryService>? _logger;
    private readonly IValidator<UpdateDeliverySettingsRequest> _settingsValidator;
    private readonly IValidator<DeliveryCheckRequest> _checkValidator;
    private readonly IValidator<DeliveryTransitionRequest> _transitionValidator;
    private readonly IValidator<AssignDeliveryRiderRequest> _assignValidator;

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
        IValidator<AssignDeliveryRiderRequest>? assignValidator = null)
    {
        _db = db; _tenant = tenant; _http = http; _time = time;
        _permissions = permissions; _tenantStatus = tenantStatus;
        _branches = branches; _membership = membership;
        _entitlements = entitlements; _orders = orders;
        _rls = rls; _logger = logger;
        _settingsValidator = settingsValidator ?? new UpdateDeliverySettingsRequestValidator();
        _checkValidator = checkValidator ?? new DeliveryCheckRequestValidator();
        _transitionValidator = transitionValidator ?? new DeliveryTransitionRequestValidator();
        _assignValidator = assignValidator ?? new AssignDeliveryRiderRequestValidator();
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

    private async Task<DeliveryResult<T>?> GuardAsync<T>(string permission, bool fresh, CancellationToken ct)
    {
        if (ActorId is null || _permissions is null)
            return Fail<T>("delivery.forbidden", "The current user does not have permission to perform this delivery operation.", 403);
        var allowed = fresh
            ? await _permissions.HasFreshPermissionAsync(permission, ct)
            : await _permissions.HasPermissionAsync(permission, ct);
        return allowed ? null
            : Fail<T>("delivery.forbidden", "The current user does not have permission to perform this delivery operation.", 403);
    }

    /// <summary>Any-of guard (settings read: store.manage OR orders.view).</summary>
    private async Task<DeliveryResult<T>?> GuardAnyAsync<T>(
        string[] permissions, CancellationToken ct)
    {
        if (ActorId is null || _permissions is null)
            return Fail<T>("delivery.forbidden", "The current user does not have permission to perform this delivery operation.", 403);
        foreach (var permission in permissions)
            if (await _permissions.HasPermissionAsync(permission, ct)) return null;
        return Fail<T>("delivery.forbidden", "The current user does not have permission to perform this delivery operation.", 403);
    }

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

    private async Task<(Guid TenantId, DeliveryResult<T>? Failure)> PreambleAnyAsync<T>(
        string[] permissions, CancellationToken ct)
    {
        if (await GuardAnyAsync<T>(permissions, ct) is { } denied) return (Guid.Empty, denied);
        if (CurrentTenantId is not { } tenantId)
            return (Guid.Empty, Fail<T>("tenant.required", "A resolved tenant is required.", 400));
        if (!await IsTenantActiveAsync(tenantId, ct))
            return (Guid.Empty, Fail<T>("delivery.tenant_suspended", "The tenant is not active; delivery operations are unavailable.", 403));
        return (tenantId, null);
    }

    private async Task<string?> FirstValidationErrorAsync<TRequest>(
        IValidator<TRequest> validator, TRequest request, CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        return validation.IsValid ? null : validation.Errors[0].ErrorMessage;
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

    internal static string? ValidatePolygon(IReadOnlyList<GeoPointDto>? polygon)
    {
        if (polygon is null) return "A delivery polygon is required.";
        if (polygon.Count < 3) return "A delivery polygon must have at least three points.";
        foreach (var point in polygon)
        {
            if (point.Latitude is < -90m or > 90m)
                return "Every delivery polygon latitude must be between -90 and 90.";
            if (point.Longitude is < -180m or > 180m)
                return "Every delivery polygon longitude must be between -180 and 180.";
        }
        return null;
    }

    internal static string SerializePolygon(IReadOnlyList<GeoPointDto> polygon)
        => JsonSerializer.Serialize(polygon);

    internal static IReadOnlyList<GeoPointDto>? ParsePolygon(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<List<GeoPointDto>>(json); }
        catch (JsonException) { return null; }
    }

    // -- Settings -----------------------------------------------------------

    private static BranchDeliverySettingsDto ToSettingsDto(
        Guid branchId, BranchDeliverySettings? row, DeliveryBranchFactsDto? branch)
        => new(branchId, row?.Enabled ?? false, row?.FeeAmount ?? 0m, row?.RadiusKm,
            row?.AreaType ?? DeliveryAreaTypes.Radius, ParsePolygon(row?.PolygonJson),
            branch?.Latitude, branch?.Longitude);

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
        var row = await SettingsRowAsync(tenantId, branchId, tracking: false, ct);
        return DeliveryResult<BranchDeliverySettingsDto>.Success(ToSettingsDto(branchId, row, branch));
    }

    public async Task<DeliveryResult<BranchDeliverySettingsDto>> UpdateSettingsAsync(
        Guid branchId, UpdateDeliverySettingsRequest request, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAsync<BranchDeliverySettingsDto>(
            DeliveryPermissionNames.SettingsManage, fresh: true, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<BranchDeliverySettingsDto>("delivery.validation", "Delivery settings are required.");
        var branch = _branches is null ? null : await _branches.GetBranchAsync(tenantId, branchId, ct);
        if (branch is null) return Fail<BranchDeliverySettingsDto>("delivery.not_found", "Branch was not found.", 404);
        if (await FirstValidationErrorAsync(_settingsValidator, request, ct) is { } validation)
            return Fail<BranchDeliverySettingsDto>("delivery.validation", validation);

        var row = await SettingsRowAsync(tenantId, branchId, tracking: true, ct);
        var areaType = NormalizeAreaType(request.DeliveryAreaType)!;
        var effectivePolygon = request.DeliveryPolygon ?? ParsePolygon(row?.PolygonJson);
        if (areaType == DeliveryAreaTypes.Polygon && effectivePolygon is null)
            return Fail<BranchDeliverySettingsDto>("delivery.validation",
                "A polygon delivery area requires a polygon: draw the area or switch the area type back to radius.");
        var effectivePolygonJson = effectivePolygon is null ? null : SerializePolygon(effectivePolygon);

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

        if (row is not null
            && request.Enabled == row.Enabled
            && request.DeliveryFeeAmount == row.FeeAmount
            && request.DeliveryRadiusKm == row.RadiusKm
            && areaType == row.AreaType
            && effectivePolygonJson == row.PolygonJson)
            return DeliveryResult<BranchDeliverySettingsDto>.Success(ToSettingsDto(branchId, row, branch));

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
        row.RadiusKm = request.DeliveryRadiusKm;
        row.AreaType = areaType;
        row.PolygonJson = effectivePolygonJson;
        row.UpdatedAtUtc = UtcNow;
        row.UpdatedBy = ActorId;
        row.ConcurrencyStamp = Guid.NewGuid();
        StageAudit(tenantId, branchId, "branch.delivery_settings_updated", "branch", branchId, null);
        if (await TrySaveAsync<BranchDeliverySettingsDto>(ct) is { } conflict) return conflict;
        _logger?.LogInformation("Delivery settings updated for branch {BranchId} of tenant {TenantId}.", branchId, tenantId);
        return DeliveryResult<BranchDeliverySettingsDto>.Success(ToSettingsDto(branchId, row, branch));
    }

    public async Task<BranchDeliverySettingsDto?> GetSettingsForBranchSystemAsync(
        Guid tenantId, Guid branchId, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var branch = _branches is null ? null : await _branches.GetBranchAsync(tenantId, branchId, ct);
        if (branch is null) return null;
        var row = await SettingsRowAsync(tenantId, branchId, tracking: false, ct);
        return ToSettingsDto(branchId, row, branch);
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
        foreach (var branchId in branchIds.Distinct())
        {
            if (!branches.TryGetValue(branchId, out var branch)) continue;
            result[branchId] = ToSettingsDto(branchId,
                byBranch.TryGetValue(branchId, out var row) ? row : null, branch);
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
        var settings = ToSettingsDto(branchId, row, branch);
        var pinRequired = settings.DeliveryAreaType == DeliveryAreaTypes.Polygon
            || settings.DeliveryRadiusKm is not null;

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

        // Exact former placement semantics: polygon mode validates the ring
        // (boundary = inside; missing/unusable ring fails closed); radius
        // mode compares the UNROUNDED distance (missing marker fails
        // closed); neither configured = address-only, no geo check.
        if (settings.DeliveryAreaType == DeliveryAreaTypes.Polygon)
        {
            if (latitude is null || longitude is null)
                return new DeliveryQuoteDto(false, "pin_required",
                    "A delivery location is required for this branch.", settings.DeliveryFeeAmount, distanceKm, true);
            if (!GeoPolygon.Contains(settings.DeliveryPolygon, latitude.Value, longitude.Value))
                return new DeliveryQuoteDto(false, "out_of_area",
                    "The delivery address is outside this branch's delivery area.", settings.DeliveryFeeAmount, distanceKm, true);
        }
        else if (settings.DeliveryRadiusKm is { } radius)
        {
            if (latitude is null || longitude is null)
                return new DeliveryQuoteDto(false, "pin_required",
                    "A delivery location is required for this branch.", settings.DeliveryFeeAmount, distanceKm, true);
            if (distance is null || distance.Value > (double)radius)
                return new DeliveryQuoteDto(false, "out_of_area",
                    "The delivery address is outside this branch's delivery area.", settings.DeliveryFeeAmount, distanceKm, true);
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
        job.CreatedAtUtc, job.UpdatedAtUtc, job.ConcurrencyStamp);

    private static DeliveryJobDto SyntheticJobDto(DeliveryOrderFactsDto order) => new(
        order.OrderId, order.BranchId, DeliveryStatus.AwaitingDispatch,
        null, null, null, null, null, order.CreatedAtUtc, null, Guid.Empty);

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
        if (order.OrderType != "Delivery")
            return Fail<DeliveryJobDto>("delivery.validation",
                "Only a delivery order can be assigned a rider.", 400);
        var job = await LoadOrCreateJobAsync(order, ct);
        if (order.IsTerminal || job.Status == DeliveryStatus.Delivered)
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
        }
        job.AssignedRiderUserId = request.RiderUserId;
        job.AssignedRiderAtUtc = request.RiderUserId is null ? null : UtcNow;
        job.AssignedRiderByUserId = request.RiderUserId is null ? null : ActorId;
        job.UpdatedAtUtc = UtcNow;
        job.ConcurrencyStamp = Guid.NewGuid();
        StageAudit(tenantId, order.BranchId, "delivery.rider_assigned", "order", orderId,
            request.RiderUserId?.ToString("N"));
        if (await TrySaveAsync<DeliveryJobDto>(ct) is { } conflict) return conflict;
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
        // Delivery advances ONLY from Ready (former Orders rule).
        if (order.OrderStatus != "Ready" || !IsTransitionAllowed(job.Status, request.TargetStatus))
        {
            _db.ChangeTracker.Clear();
            return Fail<DeliveryJobDto>("delivery.invalid_transition",
                "Fulfillment cannot advance from its current state.", 409);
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
        var job = await JobRowAsync(tenantId, orderId, tracking: false, ct);
        var history = await GetHistoryAsync(tenantId, orderId, ct);
        return DeliveryResult<DeliveryOrderDetailDto>.Success(new DeliveryOrderDetailDto(
            job is null ? SyntheticJobDto(order) : ToJobDto(job), history, order));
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

    public async Task<DeliveryResult<IReadOnlyList<DeliveryBoardItemDto>>> GetBoardAsync(
        Guid? branchId, DeliveryStatus? status, CancellationToken ct = default)
    {
        var (tenantId, failure) = await PreambleAsync<IReadOnlyList<DeliveryBoardItemDto>>(
            DeliveryPermissionNames.BoardView, fresh: false, ct);
        if (failure is not null) return failure;
        var orders = _orders is null
            ? Array.Empty<DeliveryOrderFactsDto>()
            : await _orders.ListDeliveryOrdersAsync(tenantId, branchId, ct);
        var jobs = await GetJobsAsync(tenantId, orders.Select(o => o.OrderId).ToArray(), ct);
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
                job.DispatchedAtUtc, job.DeliveredAtUtc, order.CreatedAtUtc));
        }
        return DeliveryResult<IReadOnlyList<DeliveryBoardItemDto>>.Success(items);
    }

    public Task OnOrderCancelledAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
    {
        // Parity: cancellation never rewrote fulfilment state; the job
        // remains as history and assign/transition guards refuse terminal
        // orders. Explicit no-op seam.
        return Task.CompletedTask;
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
