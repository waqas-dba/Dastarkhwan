using System.Diagnostics;
using System.Security.Claims;
using CoreKit.Tenant.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoreKit.Tenant.Resolution;

/// <summary>
/// Finds the tenant of each request. If a tenant is identified it must exist and be Active, and every
/// strategy that found one must agree. Requests that identify no tenant continue without one
/// (use RequireTenant() on routes that need a tenant).
///
/// After resolving a tenant, the middleware validates that the authenticated user is a current
/// member of that tenant. Removed or never-members are refused even when they hold a valid JWT with
/// a tenant claim. ICurrentTenant is set for successfully resolved active tenants, including valid
/// anonymous storefront requests; IAccessScopeContext.Current is published only after authenticated
/// membership validation succeeds.
/// </summary>
public sealed class TenantResolutionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly TenantResolutionOptions _options;
    private readonly ILogger<TenantResolutionMiddleware> _logger;

    public TenantResolutionMiddleware(RequestDelegate next, IOptions<TenantOptions> options, ILogger<TenantResolutionMiddleware> logger)
    {
        _next = next;
        _options = options.Value.Resolution;
        _logger = logger;
    }

    public async Task InvokeAsync(
        HttpContext context,
        ITenantMembershipReader membershipReader,
        IEnumerable<ITenantResolutionStrategy> strategies,
        ITenantInfoProvider provider,
        ITenantContextSetter setter)
    {
        // Skip tenant resolution for excluded paths (account/platform routes, health checks, etc.)
        var path = context.Request.Path.Value ?? string.Empty;
        _logger.LogDebug("TenantResolutionMiddleware invoked for path: {Path}", path);
        
        if (_options.ExcludedPathPrefixes.Any(prefix => IsExcludedPath(path, prefix))
            && !IsTenantPlanRequest(context.Request))
        {
            // FA-BE-03: excluded (incl. anonymous public) routes carry NO
            // tenant scope — clear any pre-existing item so the RLS GUC
            // cannot be poisoned by an authenticated caller's tenant.
            context.Items.Remove(TenantContextItemKeys.TenantId);
            _logger.LogDebug("Path {Path} is excluded from tenant resolution", path);
            await _next(context);
            return;
        }

        context.Items.Remove(TenantContextItemKeys.TenantId);

        var ct = context.RequestAborted;
        var identifiers = new List<TenantIdentifier>();

        foreach (var strategy in strategies.OrderBy(s => s.Order))
        {
            _logger.LogDebug("Running tenant resolution strategy: {Strategy} (Order: {Order})", strategy.GetType().Name, strategy.Order);
            var identifier = await strategy.ResolveAsync(context, ct);

            if (identifier is not null)
            {
                _logger.LogDebug("Strategy {Strategy} returned identifier: {Identifier}", strategy.GetType().Name, identifier);
                identifiers.Add(identifier);
            }
            else
            {
                _logger.LogDebug("Strategy {Strategy} returned null", strategy.GetType().Name);
            }
        }

        if (identifiers.Count == 0)
        {
            _logger.LogDebug("No tenant identifiers found, continuing without tenant");
            await _next(context);
            return;
        }

        var tenants = new List<TenantInfo>();

        foreach (var identifier in identifiers)
        {
            TenantInfo? info = null;

            if (identifier.Id is { } id)
                info = await provider.GetByIdAsync(id, ct);

            if (info is null)
            {
                _logger.LogWarning("Tenant not found for identifier: {Identifier}", identifier);
                await WriteErrorAsync(context, TenantErrors.UnknownTenant);
                return;
            }

            tenants.Add(info);
        }

        if (tenants.Select(t => t.Id).Distinct().Count() > 1)
        {
            _logger.LogWarning("Multiple different tenant IDs found: {TenantIds}", string.Join(", ", tenants.Select(t => t.Id)));
            await WriteErrorAsync(context, TenantErrors.Mismatch);
            return;
        }

        var tenant = tenants[0];

        if (tenant.Status != TenantStatus.Active)
        {
            // Narrow Notifications carve-out: a SUSPENDED tenant's
            // current member may still reach /notifications/* (device
            // registration/status/preferences/test) — billing and
            // account-safety phone alerts are for exactly that owner,
            // and the service re-checks membership + category rules
            // in-layer. Every other route, status (Pending/Archived),
            // anonymous caller and non-member keeps the status error.
            // Tenant scope is published exactly as for an Active
            // tenant so RLS/ambient legs behave identically.
            if (tenant.Status == TenantStatus.Suspended
                && IsNotificationsPath(path)
                && context.User.Identity?.IsAuthenticated == true
                && GetUserId(context.User) is { } notificationsUserId
                && await FindMembershipAsync(context, membershipReader, tenant.Id,
                    notificationsUserId, ct, allowSuspendedTenant: true) is not null)
            {
                setter.Set(tenant.Id);
                context.Items[TenantContextItemKeys.TenantId] = tenant.Id;
                await _next(context);
                return;
            }
            _logger.LogWarning("Tenant {TenantId} is not active: {Status}", tenant.Id, tenant.Status);
            await WriteErrorAsync(context, TenantErrors.ForStatus(tenant.Status));
            return;
        }

        // Validate current membership for authenticated users. A valid JWT with a tenant claim is
        // not enough - the user must currently be a member of the resolved tenant. Removed members
        // are refused even when their token has not expired. An authenticated request without a
        // valid user ID cannot be mapped to a member and is refused.
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var userId = GetUserId(context.User);
            _logger.LogDebug("Authenticated user ID: {UserId}", userId);
            if (userId is null)
            {
                _logger.LogWarning("Invalid user identity - no user ID found in claims");
                await WriteErrorAsync(context, TenantErrors.Forbidden("Invalid user identity."));
                return;
            }
            // The membership lookup runs as "system" (RLS plan §5, the
            // RlsMiddleware platform-lookup precedent): TENANT_Members is a
            // policy table and the tenant GUC is only published AFTER this
            // check passes, so under the RLS interceptors the lookup would
            // see zero rows and refuse every genuine member. IRlsSystemScope
            // is resolved per-request and is null while RLS is disabled, so
            // the check runs identically then.
            var member = await FindMembershipAsync(context, membershipReader, tenant.Id, userId.Value, ct);
            if (member is null)
            {
                _logger.LogWarning("User {UserId} is not a member of tenant {TenantId}", userId, tenant.Id);
                await WriteErrorAsync(context, TenantErrors.Forbidden("You are not a member of this tenant."));
                return;
            }

            setter.Set(tenant.Id);
            context.Items[TenantContextItemKeys.TenantId] = tenant.Id;
            _logger.LogDebug("Tenant {TenantId} set for user {UserId}", tenant.Id, userId);

            await _next(context);
            return;
        }

        // Publish tenant scope for RLS on anonymous tenant-facing requests. Access permission scope
        // remains unavailable because ClaimsAccessScopeContext requires an authenticated user.
        setter.Set(tenant.Id);
        context.Items[TenantContextItemKeys.TenantId] = tenant.Id;
        _logger.LogDebug("Tenant {TenantId} set for anonymous request", tenant.Id);

        await _next(context);
    }

    private static bool IsNotificationsPath(string path)
        => path.Equals("/notifications", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("/notifications/", StringComparison.OrdinalIgnoreCase);

    private async Task<TenantMemberInfo?> FindMembershipAsync(
        HttpContext context,
        ITenantMembershipReader membershipReader,
        Guid tenantId,
        Guid userId,
        CancellationToken ct,
        bool allowSuspendedTenant = false)
    {
        // Fail closed: a membership lookup that cannot run — no request
        // services in a partial composition, or the reader itself failing —
        // denies access (403 via the null member path), never a 500 and
        // never an accidental pass. The RLS system scope is still entered
        // whenever it is available.
        try
        {
            using var systemScope = context.RequestServices?
                .GetService<CoreKit.Access.Contracts.IRlsSystemScope>()?.EnterSystem();
            return allowSuspendedTenant
                ? await membershipReader.FindAllowingSuspendedTenantAsync(tenantId, userId, ct)
                : await membershipReader.FindFreshAsync(tenantId, userId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Membership lookup failed for user {UserId} in tenant {TenantId}; denying access",
                userId, tenantId);
            return null;
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, TenantError error)
    {
        var (statusCode, title) = MapErrorKind(error.Kind);
        var payload = new Dictionary<string, object?>
        {
            ["type"] = $"urn:corekit:tenant:error:{error.Code}",
            ["title"] = title,
            ["status"] = statusCode,
            ["detail"] = error.Message,
            ["errorCode"] = error.Code,
            ["traceId"] = Activity.Current?.Id ?? context.TraceIdentifier
        };

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/problem+json";
        await System.Text.Json.JsonSerializer.SerializeAsync(
            context.Response.Body,
            payload,
            (System.Text.Json.JsonSerializerOptions?)null,
            context.RequestAborted);
    }

    private static (int StatusCode, string Title) MapErrorKind(TenantErrorKind kind) => kind switch
    {
        TenantErrorKind.Validation => (StatusCodes.Status400BadRequest, "Invalid request"),
        TenantErrorKind.Unauthorized => (StatusCodes.Status401Unauthorized, "Unauthorized"),
        TenantErrorKind.Forbidden => (StatusCodes.Status403Forbidden, "Forbidden"),
        TenantErrorKind.NotFound => (StatusCodes.Status404NotFound, "Not found"),
        TenantErrorKind.Conflict => (StatusCodes.Status409Conflict, "Conflict"),
        _ => (StatusCodes.Status500InternalServerError, "Internal server error")
    };

    /// <summary>/subscription/plans is dual-use: GET is the anonymous
    /// catalogue (FA-BE-03 exclusion), POST is the authenticated tenant
    /// plan request and must resolve tenant scope like every other
    /// subscription write. Excluding by path alone made POST fail with
    /// access.scope_required before authorization could run.</summary>
    private static bool IsTenantPlanRequest(HttpRequest request)
        => string.Equals(request.Path.Value?.TrimEnd('/'), "/subscription/plans",
               StringComparison.OrdinalIgnoreCase)
           && HttpMethods.IsPost(request.Method);

    private static bool IsExcludedPath(string path, string prefix)
    {
        var normalized = prefix.TrimEnd('/');
        if (normalized.Length == 0)
            return path.Length == 0 || path == "/";

        return path.Equals(normalized, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(normalized + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static Guid? GetUserId(ClaimsPrincipal user)
    {
        var value = user.FindFirst("sub")?.Value
            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        return Guid.TryParse(value, out var id) && id != Guid.Empty ? id : null;
    }
}
