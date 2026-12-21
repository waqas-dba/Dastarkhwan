using System.Security.Claims;
using CoreKit.Access.Contracts;
using CoreKit.Notifications.Contracts;
using CoreKit.Notifications.Domain;
using CoreKit.Notifications.Persistence;
using CoreKit.Notifications.Push;
using CoreKit.Notifications.Validation;
using CoreKit.Tenant.Abstractions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CoreKit.Notifications.Services;

/// <summary>
/// The Notifications module service: device bindings, preferences,
/// push status, test alerts, ledger raises and tenant purge.
/// Fan-out/dispatch live in the partials beside this file.
///
/// Binding discipline: (scope, tenant, user) always comes from the
/// authenticated context, never the request body. One active
/// binding per identifier across both planes; a differing-user
/// register/deregister/status call revokes the prior binding
/// (shared-device rule, Lane D F-02) and reveals nothing about it —
/// responses are uniform, there is no existence oracle for another
/// tenant's identifier.
///
/// RLS GUC per path: tenant-plane reads/writes of the caller's own
/// rows ride the ambient tenant leg; the cross-binding revoke leg
/// and every platform-plane write enter system scope AFTER the
/// membership check passes, with explicit scope/tenant/user
/// predicates on every query (FA-DB-01 check-then-scope).
/// </summary>
public sealed partial class NotificationsService
    : INotificationsService, INotificationEventRaiser, ITenantDataPurge
{
    /// <summary>Active devices per (scope, tenant, user). Oldest
    /// binding is revoked on overflow (reason cap). A safety bound,
    /// not a plan value.</summary>
    internal const int MaxDevicesPerUser = 10;

    /// <summary>Test alerts per user per hour (service-level, on top
    /// of endpoint rate limiting).</summary>
    internal const int MaxTestsPerHour = 5;

    private readonly NotificationsDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IHttpContextAccessor _http;
    private readonly TimeProvider _time;
    private readonly PushOptions _options;
    private readonly RecipientResolver _resolver;
    private readonly PushEligibility _eligibility;
    private readonly IPushSender _sender;
    private readonly IPushSourceReader? _sources;
    private readonly INotificationsTenantStatusChecker? _tenantStatus;
    private readonly IRlsSystemScope? _rls;
    private readonly ILogger<NotificationsService>? _logger;
    private readonly IValidator<RegisterDeviceRequest> _registerValidator;
    private readonly IValidator<UpdatePreferenceRequest> _preferenceValidator;
    private readonly Func<TimeSpan> _jitter;

    public NotificationsService(
        NotificationsDbContext db,
        ICurrentTenant tenant,
        IHttpContextAccessor http,
        TimeProvider time,
        PushOptions options,
        RecipientResolver resolver,
        PushEligibility eligibility,
        IPushSender sender,
        IPushSourceReader? sources = null,
        INotificationsTenantStatusChecker? tenantStatus = null,
        IRlsSystemScope? rls = null,
        ILogger<NotificationsService>? logger = null,
        IValidator<RegisterDeviceRequest>? registerValidator = null,
        IValidator<UpdatePreferenceRequest>? preferenceValidator = null,
        Func<TimeSpan>? jitter = null)
    {
        _db = db;
        _tenant = tenant;
        _http = http;
        _time = time;
        _options = options;
        _resolver = resolver;
        _eligibility = eligibility;
        _sender = sender;
        _sources = sources;
        _tenantStatus = tenantStatus;
        _rls = rls;
        _logger = logger;
        _registerValidator = registerValidator ?? new RegisterDeviceRequestValidator();
        _preferenceValidator = preferenceValidator ?? new UpdatePreferenceRequestValidator();
        _jitter = jitter ?? (() => TimeSpan.FromSeconds(Random.Shared.Next(0, 11)));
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

    private static NotificationResult<T> Fail<T>(string code, string message, int status = 400)
        => NotificationResult<T>.Fail(code, message, status);

    private static NotificationResult<T> Forbidden<T>()
        => Fail<T>("notifications.forbidden",
            "The current user cannot manage phone alerts here.", 403);

    /// <summary>Resolved caller plane. TenantId is the real tenant
    /// on the tenant plane and the platform sentinel on the
    /// platform plane — the same value rows are stored with.</summary>
    private sealed record CallerScope(string Scope, Guid TenantId, Guid UserId);

    private async Task<(CallerScope? Caller, NotificationResult<T>? Failure)> ResolveCallerAsync<T>(
        string scope, CancellationToken ct)
    {
        if (ActorId is not { } userId)
            return (null, Forbidden<T>());
        if (scope == NotificationScopes.Platform)
        {
            if (!await _resolver.IsMemberAsync(scope, AccessScope.PlatformId, userId, ct))
                return (null, Forbidden<T>());
            return (new CallerScope(scope, AccessScope.PlatformId, userId), null);
        }
        if (!_tenant.IsResolved || _tenant.Id is not { } tenantId || tenantId == Guid.Empty)
            return (null, Fail<T>("tenant.required", "A resolved tenant is required.", 400));
        if (!await _resolver.IsMemberAsync(scope, tenantId, userId, ct))
            return (null, Forbidden<T>());
        return (new CallerScope(scope, tenantId, userId), null);
    }

    // -----------------------------------------------------------------
    // Devices
    // -----------------------------------------------------------------

    public Task<NotificationResult<RegisterDeviceResponse>> RegisterDeviceAsync(
        RegisterDeviceRequest request, CancellationToken ct = default)
        => RegisterAsync(NotificationScopes.Tenant, request, ct);

    public Task<NotificationResult<RegisterDeviceResponse>> RegisterPlatformDeviceAsync(
        RegisterDeviceRequest request, CancellationToken ct = default)
        => RegisterAsync(NotificationScopes.Platform, request, ct);

    private async Task<NotificationResult<RegisterDeviceResponse>> RegisterAsync(
        string scope, RegisterDeviceRequest request, CancellationToken ct)
    {
        var (caller, failure) = await ResolveCallerAsync<RegisterDeviceResponse>(scope, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<RegisterDeviceResponse>("notifications.validation", "A device identifier is required.");
        var validation = await _registerValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return NotificationResult<RegisterDeviceResponse>.Fail(
                "notifications.validation", validation.Errors[0].ErrorMessage, 400,
                validation.Errors.Select(e => new NotificationFieldError(
                    JsonField(e.PropertyName), e.ErrorMessage)).ToArray());

        // Registration is never entitlement/flag gated; the only
        // tenant-status leg refuses pending/archived/unknown tenants.
        // Suspended tenants register: billing alerts are for them.
        // (ResolveCallerAsync already applied the same status gate
        // through membership; this is the explicit second leg.)
        if (scope == NotificationScopes.Tenant
            && (_tenantStatus is null
                || await _tenantStatus.GetTenantStatusAsync(caller!.TenantId, ct)
                    is not ("Active" or "Suspended")))
            return Forbidden<RegisterDeviceResponse>();

        var identifier = request.Identifier.Trim();
        var kind = request.Kind.Trim().ToLowerInvariant();
        var hint = string.IsNullOrWhiteSpace(request.PlatformHint)
            ? null : request.PlatformHint.Trim().ToLowerInvariant();
        var now = UtcNow;

        using var _ = _rls?.EnterSystem();
        var active = await ActiveBindingAsync(identifier, ct);
        if (active is not null
            && active.Scope == caller!.Scope
            && active.TenantId == caller.TenantId
            && active.UserId == caller.UserId)
        {
            // Same binding re-reporting (login/app load): refresh
            // last-seen, keep FirstRegisteredAtUtc so the
            // device-after-event rule keeps its meaning.
            active.IdentifierKind = kind;
            active.PlatformHint = hint ?? active.PlatformHint;
            active.LastSeenAtUtc = now;
            await _db.SaveChangesAsync(ct);
            return NotificationResult<RegisterDeviceResponse>.Success(
                new RegisterDeviceResponse(active.Id, "registered"));
        }

        if (active is not null)
        {
            // Shared device: previous binding stops receiving the
            // moment the next user/tenant/plane registers.
            active.RevokedAtUtc = now;
            active.RevokeReason = active.UserId != caller!.UserId ? "user_change"
                : active.Scope != caller.Scope ? "scope_switch" : "tenant_switch";
        }

        var device = new DeviceRegistration
        {
            Id = Guid.NewGuid(),
            Scope = caller!.Scope,
            TenantId = caller.TenantId,
            UserId = caller.UserId,
            Identifier = identifier,
            IdentifierKind = kind,
            PlatformHint = hint,
            FirstRegisteredAtUtc = now,
            LastSeenAtUtc = now,
        };
        _db.Devices.Add(device);
        await EnforceDeviceCapAsync(caller, now, ct);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Lost a registration race on the unique active
            // identifier: re-read and answer with the winner when it
            // is the caller's own binding, else one retry as the
            // newest registration (last wins).
            _db.ChangeTracker.Clear();
            var winner = await ActiveBindingAsync(identifier, ct);
            if (winner is not null && winner.Scope == caller.Scope
                && winner.TenantId == caller.TenantId && winner.UserId == caller.UserId)
                return NotificationResult<RegisterDeviceResponse>.Success(
                    new RegisterDeviceResponse(winner.Id, "registered"));
            if (winner is not null)
            {
                winner.RevokedAtUtc = UtcNow;
                winner.RevokeReason = "user_change";
            }
            device.Id = Guid.NewGuid();
            _db.Devices.Add(device);
            await _db.SaveChangesAsync(ct);
        }
        return NotificationResult<RegisterDeviceResponse>.Success(
            new RegisterDeviceResponse(device.Id, "registered"));
    }

    public Task<NotificationResult<DeregisterDeviceResponse>> DeregisterDeviceAsync(
        DeregisterDeviceRequest request, CancellationToken ct = default)
        => DeregisterAsync(NotificationScopes.Tenant, request, ct);

    public Task<NotificationResult<DeregisterDeviceResponse>> DeregisterPlatformDeviceAsync(
        DeregisterDeviceRequest request, CancellationToken ct = default)
        => DeregisterAsync(NotificationScopes.Platform, request, ct);

    private async Task<NotificationResult<DeregisterDeviceResponse>> DeregisterAsync(
        string scope, DeregisterDeviceRequest request, CancellationToken ct)
    {
        var (caller, failure) = await ResolveCallerAsync<DeregisterDeviceResponse>(scope, ct);
        if (failure is not null) return failure;
        // Idempotent and uniform: unknown, blank and already-revoked
        // identifiers answer the same success. A binding owned by a
        // different user is still revoked (user-change rule).
        if (!string.IsNullOrWhiteSpace(request?.Identifier))
        {
            using var _ = _rls?.EnterSystem();
            var active = await ActiveBindingAsync(request.Identifier.Trim(), ct);
            if (active is not null)
            {
                active.RevokedAtUtc = UtcNow;
                active.RevokeReason = active.UserId == caller!.UserId
                    && active.Scope == caller.Scope && active.TenantId == caller.TenantId
                    ? "logout" : "user_change";
                await _db.SaveChangesAsync(ct);
            }
        }
        return NotificationResult<DeregisterDeviceResponse>.Success(
            new DeregisterDeviceResponse("deregistered"));
    }

    private Task<DeviceRegistration?> ActiveBindingAsync(string identifier, CancellationToken ct)
        => _db.Devices.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Identifier == identifier && x.RevokedAtUtc == null, ct);

    private async Task EnforceDeviceCapAsync(CallerScope caller, DateTime now, CancellationToken ct)
    {
        var mine = await _db.Devices.IgnoreQueryFilters()
            .Where(x => x.Scope == caller.Scope && x.TenantId == caller.TenantId
                && x.UserId == caller.UserId && x.RevokedAtUtc == null)
            .OrderBy(x => x.FirstRegisteredAtUtc)
            .ToListAsync(ct);
        // +1 for the row being added in this save.
        while (mine.Count + 1 > MaxDevicesPerUser)
        {
            var oldest = mine[0];
            mine.RemoveAt(0);
            oldest.RevokedAtUtc = now;
            oldest.RevokeReason = "cap";
        }
    }

    // -----------------------------------------------------------------
    // Status + preferences
    // -----------------------------------------------------------------

    public Task<NotificationResult<PushStatusResponse>> GetPushStatusAsync(
        PushStatusRequest request, CancellationToken ct = default)
        => StatusAsync(NotificationScopes.Tenant, request, ct);

    public Task<NotificationResult<PushStatusResponse>> GetPlatformPushStatusAsync(
        PushStatusRequest request, CancellationToken ct = default)
        => StatusAsync(NotificationScopes.Platform, request, ct);

    private async Task<NotificationResult<PushStatusResponse>> StatusAsync(
        string scope, PushStatusRequest request, CancellationToken ct)
    {
        var (caller, failure) = await ResolveCallerAsync<PushStatusResponse>(scope, ct);
        if (failure is not null) return failure;

        // Platform rows sit behind the sentinel tenant: under FORCE
        // RLS the tenant leg can never see them, so after the
        // membership check the whole platform status read (binding,
        // count, preferences) rides the system leg with explicit
        // scope/tenant/user predicates. Tenant status rides the
        // ambient tenant leg for its own rows.
        using var systemScope = scope == NotificationScopes.Platform
            ? _rls?.EnterSystem()
            : null;

        var thisDevice = false;
        if (!string.IsNullOrWhiteSpace(request?.Identifier))
        {
            using var _ = _rls?.EnterSystem();
            var active = await ActiveBindingAsync(request.Identifier.Trim(), ct);
            if (active is not null)
            {
                if (active.Scope == caller!.Scope && active.TenantId == caller.TenantId
                    && active.UserId == caller.UserId)
                {
                    thisDevice = true;
                    active.LastSeenAtUtc = UtcNow;
                    await _db.SaveChangesAsync(ct);
                }
                else
                {
                    // Differing-user status call: revoke the prior
                    // binding, report only "not registered" (F-02/F-12
                    // — the prior owner is never named).
                    active.RevokedAtUtc = UtcNow;
                    active.RevokeReason = "user_change";
                    await _db.SaveChangesAsync(ct);
                }
            }
        }

        var deviceCount = await _db.Devices.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.Scope == caller!.Scope && x.TenantId == caller.TenantId
                && x.UserId == caller.UserId && x.RevokedAtUtc == null, ct);
        var preferences = await PreferencesForAsync(caller!, ct);
        return NotificationResult<PushStatusResponse>.Success(new PushStatusResponse(
            Configured: _options.IsConfigured,
            FlagEnabled: await _eligibility.IsFlagEnabledAsync(caller!.Scope, caller.TenantId, ct),
            Entitled: await _eligibility.IsEntitledAsync(caller.Scope, caller.TenantId, ct),
            ThisDeviceRegistered: thisDevice,
            DeviceCount: deviceCount,
            Preferences: preferences,
            EligibleCategories: preferences.Select(p => p.Category).ToArray(),
            Firebase: _options.IsConfigured ? _options.PublicConfig : null));
    }

    private async Task<IReadOnlyList<NotificationPreferenceDto>> PreferencesForAsync(
        CallerScope caller, CancellationToken ct)
    {
        var eligible = await _resolver.EligibleCategoriesAsync(
            caller.Scope, caller.TenantId, caller.UserId, ct);
        var stored = await _db.Preferences.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Scope == caller.Scope && x.TenantId == caller.TenantId
                && x.UserId == caller.UserId)
            .ToDictionaryAsync(x => x.Category, x => x.Enabled, ct);
        // Stable category order (orders, billing, security,
        // platform_ops) restricted to the caller's eligible set.
        return NotificationCategories.All
            .Where(eligible.Contains)
            .Select(category => new NotificationPreferenceDto(
                category,
                category == NotificationCategories.Security
                    || !stored.TryGetValue(category, out var enabled) || enabled,
                category == NotificationCategories.Security))
            .ToArray();
    }

    public Task<NotificationResult<IReadOnlyList<NotificationPreferenceDto>>> UpdatePreferenceAsync(
        UpdatePreferenceRequest request, CancellationToken ct = default)
        => UpdatePreferenceCoreAsync(NotificationScopes.Tenant, request, ct);

    public Task<NotificationResult<IReadOnlyList<NotificationPreferenceDto>>> UpdatePlatformPreferenceAsync(
        UpdatePreferenceRequest request, CancellationToken ct = default)
        => UpdatePreferenceCoreAsync(NotificationScopes.Platform, request, ct);

    private async Task<NotificationResult<IReadOnlyList<NotificationPreferenceDto>>> UpdatePreferenceCoreAsync(
        string scope, UpdatePreferenceRequest request, CancellationToken ct)
    {
        var (caller, failure) =
            await ResolveCallerAsync<IReadOnlyList<NotificationPreferenceDto>>(scope, ct);
        if (failure is not null) return failure;
        if (request is null)
            return Fail<IReadOnlyList<NotificationPreferenceDto>>(
                "notifications.validation", "A category is required.");
        var validation = await _preferenceValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return NotificationResult<IReadOnlyList<NotificationPreferenceDto>>.Fail(
                "notifications.validation", validation.Errors[0].ErrorMessage, 400,
                validation.Errors.Select(e => new NotificationFieldError(
                    JsonField(e.PropertyName), e.ErrorMessage)).ToArray());

        var category = request.Category.Trim().ToLowerInvariant();
        // Security is mandatory: setting it is a validation error,
        // never a silent ignore and never a stored row.
        if (category == NotificationCategories.Security)
            return NotificationResult<IReadOnlyList<NotificationPreferenceDto>>.Fail(
                "notifications.validation",
                "Safety alerts about your account are always on and cannot be turned off.",
                400, new[] { new NotificationFieldError("category",
                    "Safety alerts about your account are always on and cannot be turned off.") });

        var eligible = await _resolver.EligibleCategoriesAsync(
            caller!.Scope, caller.TenantId, caller.UserId, ct);
        if (!eligible.Contains(category))
            return Fail<IReadOnlyList<NotificationPreferenceDto>>(
                "notifications.category_not_eligible",
                "This alert type is not available for your account.", 403);

        using var _ = _rls?.EnterSystem();
        var row = await _db.Preferences.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Scope == caller.Scope && x.TenantId == caller.TenantId
                && x.UserId == caller.UserId && x.Category == category, ct);
        if (row is null)
        {
            _db.Preferences.Add(new NotificationPreference
            {
                Scope = caller.Scope,
                TenantId = caller.TenantId,
                UserId = caller.UserId,
                Category = category,
                Enabled = request.Enabled,
                UpdatedAtUtc = UtcNow,
            });
        }
        else
        {
            row.Enabled = request.Enabled;
            row.UpdatedAtUtc = UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        return NotificationResult<IReadOnlyList<NotificationPreferenceDto>>.Success(
            await PreferencesForAsync(caller, ct));
    }

    // -----------------------------------------------------------------
    // Test alert (own device only)
    // -----------------------------------------------------------------

    public Task<NotificationResult<TestDeviceResponse>> SendTestAsync(
        TestDeviceRequest request, CancellationToken ct = default)
        => TestAsync(NotificationScopes.Tenant, request, ct);

    public Task<NotificationResult<TestDeviceResponse>> SendPlatformTestAsync(
        TestDeviceRequest request, CancellationToken ct = default)
        => TestAsync(NotificationScopes.Platform, request, ct);

    private async Task<NotificationResult<TestDeviceResponse>> TestAsync(
        string scope, TestDeviceRequest request, CancellationToken ct)
    {
        var (caller, failure) = await ResolveCallerAsync<TestDeviceResponse>(scope, ct);
        if (failure is not null) return failure;
        if (string.IsNullOrWhiteSpace(request?.Identifier))
            return Fail<TestDeviceResponse>("notifications.validation", "A device identifier is required.");

        using var _ = _rls?.EnterSystem();
        var device = await ActiveBindingAsync(request.Identifier.Trim(), ct);
        if (device is null || device.Scope != caller!.Scope
            || device.TenantId != caller.TenantId || device.UserId != caller.UserId)
        {
            // Own device only; a foreign binding is neither used nor
            // named (and a test call never revokes it — status/
            // register/deregister own that rule).
            return NotificationResult<TestDeviceResponse>.Success(
                new TestDeviceResponse("suppressed", "device_not_registered"));
        }

        var now = UtcNow;
        var recentTests = await _db.Events.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(x => x.Source == PushKindCatalog.SourceNotifications
                && x.Kind == PushKindCatalog.TestKind
                && x.Scope == caller.Scope && x.TenantId == caller.TenantId
                && x.SubjectUserId == caller.UserId
                && x.CreatedAtUtc >= now.AddHours(-1), ct);
        if (recentTests >= MaxTestsPerHour)
            return NotificationResult<TestDeviceResponse>.Success(
                new TestDeviceResponse("suppressed", "rate_limited"));

        // Ledger event + delivery, so the test exercises the real
        // path and leaves the same audit shape as a real alert.
        PushKindCatalog.TryGet(PushKindCatalog.SourceNotifications,
            PushKindCatalog.TestKind, out var definition);
        var evt = new NotificationEvent
        {
            Id = Guid.NewGuid(),
            Scope = caller.Scope,
            TenantId = caller.TenantId,
            Source = PushKindCatalog.SourceNotifications,
            DedupeKey = $"test:{device.Id:N}:{Guid.NewGuid():N}",
            Kind = PushKindCatalog.TestKind,
            Category = caller.Scope == NotificationScopes.Platform
                ? NotificationCategories.PlatformOps
                : NotificationCategories.Orders,
            SubjectUserId = caller.UserId,
            CreatedAtUtc = now,
            ExpiresAtUtc = now + definition.Ttl,
        };
        var delivery = NewDelivery(evt, device, now);
        _db.Events.Add(evt);
        _db.Deliveries.Add(delivery);
        await _db.SaveChangesAsync(ct);

        // Preference-off does not suppress the test; config/flag/
        // entitlement do, with the honest reason. Platform test has
        // no entitlement leg (platform_ops category above).
        var reason = await _eligibility.SuppressionReasonAsync(
            caller.Scope, caller.TenantId, caller.UserId, evt.Category,
            checkPreference: false, ct);
        if (reason is not null)
        {
            MarkSuppressed(delivery, reason, UtcNow);
            await _db.SaveChangesAsync(ct);
            return NotificationResult<TestDeviceResponse>.Success(
                new TestDeviceResponse("suppressed", reason));
        }

        var outcome = await AttemptSendAsync(evt, definition, device, delivery, ct,
            deepLinkOverride: caller.Scope == NotificationScopes.Platform
                ? "/platform"
                : null);
        await _db.SaveChangesAsync(ct);
        return NotificationResult<TestDeviceResponse>.Success(outcome switch
        {
            PushSendOutcome.Accepted => new TestDeviceResponse("accepted"),
            PushSendOutcome.InvalidDevice => new TestDeviceResponse("suppressed", "device_not_registered"),
            PushSendOutcome.NotConfigured => new TestDeviceResponse("suppressed", SuppressionReasons.NotConfigured),
            PushSendOutcome.RetryLater => new TestDeviceResponse("suppressed", "provider_unavailable"),
            _ => new TestDeviceResponse("suppressed", "provider_rejected"),
        });
    }

    // -----------------------------------------------------------------
    // Trusted lifecycle revocation
    // -----------------------------------------------------------------

    public async Task RevokeUserDevicesAsync(Guid userId, Guid? tenantId = null, CancellationToken ct = default)
    {
        using var _ = _rls?.EnterSystem();
        var query = _db.Devices.IgnoreQueryFilters()
            .Where(x => x.UserId == userId && x.RevokedAtUtc == null);
        if (tenantId is { } tid)
            query = query.Where(x => x.Scope == NotificationScopes.Tenant && x.TenantId == tid);
        var rows = await query.ToListAsync(ct);
        foreach (var row in rows)
        {
            row.RevokedAtUtc = UtcNow;
            row.RevokeReason = tenantId is null ? "deactivated" : "member_removed";
        }
        if (rows.Count > 0)
            await _db.SaveChangesAsync(ct);
    }

    internal static string JsonField(string propertyName)
        => string.IsNullOrEmpty(propertyName)
            ? propertyName
            : char.ToLowerInvariant(propertyName[0]) + propertyName[1..];
}
