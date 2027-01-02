using CoreKit.Access.Contracts;
using CoreKit.Access.Endpoints;
using CoreKit.Access.Persistence;
using CoreKit.Access.Rls;
using CoreKit.Catalog.Persistence;
using CoreKit.Delivery.Persistence;
using CoreKit.Printing.Persistence;
using CoreKit.FeatureFlags.Persistence;
using CoreKit.Notifications.Persistence;
using CoreKit.Orders.Persistence;
using CoreKit.Payments.Persistence;
using CoreKit.Identity.Constants;
using CoreKit.Identity.Endpoints;
using CoreKit.Identity.Persistence;
using CoreKit.Store.Persistence;
using CoreKit.Subscription.Persistence;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Endpoints;
using CoreKit.Tenant.Extensions;
using CoreKit.Tenant.Persistence;
using Dastarkhwan.Integration.Endpoints;
using Dastarkhwan.Web.Configuration;
using Dastarkhwan.Web.Email;
using Dastarkhwan.Web.ErrorHandling;
using Dastarkhwan.Web.Media;
using Dastarkhwan.Web.Middleware;
using Dastarkhwan.Web.SharePreview;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Net;

namespace Dastarkhwan.Web.Composition;

/// <summary>
/// Request-pipeline and endpoint composition for the Web host (D-032): health endpoints,
/// the middleware pipeline, the host-gated platform routes, the module endpoints and the
/// Development-only endpoints. These are the Program.cs pipeline blocks, moved unchanged;
/// middleware order and endpoint registration order are load-bearing — do not reorder.
/// </summary>
public static class PipelineComposition
{
    // AUTH-BE-03: warn once per process, not per request.
    private static int _insecureCookieTransportWarned;

    public static WebApplication MapHealthEndpoints(this WebApplication app)
    {
        // Health probes are intentionally anonymous (N-13 audit): load
        // balancers and orchestrators poll them without credentials. The
        // explicit AllowAnonymous keeps them reachable under the fallback
        // authorization policy.
        // MVP-01: health carries the build stamp so a probe answer also
        // names the running release (commit sha only, no secrets).
        app.MapGet("/health/live", () => Results.Ok(new
            {
                status = "live",
                build = BuildInfo.Current,
            }))
            .AllowAnonymous();

        // MVP-01: the running pair identifies itself for support
        // ("which build is live?"). Public release facts only — service,
        // version, commit sha, build date; no configuration, host or
        // secret material ever leaves this endpoint.
        app.MapGet("/version", () => Results.Ok(BuildInfo.Current))
            .AllowAnonymous();

        // FIX (low): unauthenticated and previously made three sequential database round-trips on every call.
        // The answer is cached briefly (5s when healthy, 1s when unhealthy) and all probes run concurrently,
        // failing closed to 503 on any database or timeout error instead of throwing 500.
        app.MapGet("/health/ready", async (
            IMemoryCache cache,
            IdentityDbContext identity,
            TenantDbContext tenant,
            AccessDbContext access,
            SubscriptionDbContext subscription,
            // QA-6 (Deep Independent Review 2026-12-05): startup migrates
            // FIVE contexts; readiness must probe all five — a dead Store
            // database previously still reported "ready".
            StoreDbContext store,
            // D-076: startup migrates six contexts; readiness probes all six — a
            // dead Catalog database must not report "ready" (the QA-6 rule).
            CatalogDbContext catalog,
            // D-115 (N-02): startup migrates seven contexts; readiness probes
            // all seven — a dead Orders database must not report "ready".
            OrdersDbContext orders,
            // D-148: startup migrates eight contexts; readiness probes
            // all eight — a dead Delivery database must not report "ready".
            DeliveryDbContext delivery,
            // D-149: nine contexts; readiness probes all nine.
            PaymentsDbContext payments,
            // D-173: ten contexts; readiness probes all ten — a dead
            // Printing database must not report "ready".
            PrintingDbContext printing,
            // VER-02: eleven contexts; readiness probes all eleven —
            // a dead FeatureFlags database must not report "ready".
            FeatureFlagsDbContext featureFlags,
            // Notifications: twelve contexts; readiness probes all
            // twelve — a dead Notifications database must not report
            // "ready".
            NotificationsDbContext notifications,
            HttpContext httpContext) =>
        {
            var reachable = await cache.GetOrCreateAsync("health.ready", async entry =>
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(httpContext.RequestAborted);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    var results = await Task.WhenAll(
                        identity.Database.CanConnectAsync(timeout.Token),
                        tenant.Database.CanConnectAsync(timeout.Token),
                        access.Database.CanConnectAsync(timeout.Token),
                        subscription.Database.CanConnectAsync(timeout.Token),
                        store.Database.CanConnectAsync(timeout.Token),
                        catalog.Database.CanConnectAsync(timeout.Token),
                        orders.Database.CanConnectAsync(timeout.Token),
                        delivery.Database.CanConnectAsync(timeout.Token),
                        payments.Database.CanConnectAsync(timeout.Token),
                        printing.Database.CanConnectAsync(timeout.Token),
                        featureFlags.Database.CanConnectAsync(timeout.Token),
                        notifications.Database.CanConnectAsync(timeout.Token));
                    var ok = results.All(static r => r);
                    entry.AbsoluteExpirationRelativeToNow = ok ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1);
                    return ok;
                }
                catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(1);
                    return false;
                }
            });

            return reachable
                ? Results.Ok(new { status = "ready", build = BuildInfo.Current })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();

        return app;
    }

    public static WebApplication UseCoreKitPipeline(this WebApplication app)
    {
        // The exception handler must be the outermost middleware: anywhere later and failures
        // from authentication, rate limiting, tenant resolution or the RLS interceptors escape
        // the canonical Problem Details envelope (verified defect: it sat after HttpsRedirection).
        // OPS-02: correlation scope wraps everything, including the
        // exception handler's own log lines.
        app.UseMiddleware<CorrelationIdMiddleware>();
        // OPS-02: one completion line per real request; registered before the
        // exception handler so the status is the final status, and after the
        // correlation middleware so ids are already in Items/scope.
        app.UseMiddleware<RequestLoggingMiddleware>();
        // VER-04 follow-up: X-App-Release rides every log scope; the
        // minimum-release gate blocks only mutating requests from a
        // too-old client and only when the operator configured a
        // minimum (unset = never blocks). The ?? string.Empty is
        // load-bearing: shipped appsettings.json carries the key as
        // null (gate off), and a null UseMiddleware argument makes
        // ActivatorUtilities fail to match the (string?) constructor
        // parameter, crashing startup (final testing D1). Blank is
        // the middleware's documented gate-off shape.
        app.UseMiddleware<AppReleaseMiddleware>(
            app.Configuration[AppReleaseMiddleware.MinimumReleaseConfigKey]
                ?? string.Empty);
        app.UsePlatformExceptionHandler();
        // PERF-01: compress as early as possible so every downstream
        // response (public menu, staff lists) benefits; registration in
        // ServiceComposition.AddWebPlatformServices.
        app.UseResponseCompression();
        // Audit E-05: bare framework errors (401/403/404/405/429 with no
        // body) get the canonical envelope; bodied responses pass through.
        app.UseFrameworkErrorEnvelope();
        // Preserve the network peer before trusted forwarded headers replace it with the client address.
        app.UseMiddleware<PlatformIngressCaptureMiddleware>();
        app.UseForwardedHeaders();
        // AUTH-BE-03: with RequireSecure on, a plain-http request to a
        // non-localhost host means refresh cookies will silently never
        // persist (browser drops Secure cookies over http) — almost
        // always a proxy/TLS misconfiguration. Warn once per process.
        var cookieRequireSecure =
            app.Configuration.GetValue<bool?>("Identity:CookieSession:RequireSecure") ?? !app.Environment.IsDevelopment();
        if (cookieRequireSecure)
        {
            app.Use(async (context, next) =>
            {
                if (!context.Request.IsHttps
                    && context.Request.Host.Host is not ("localhost" or "127.0.0.1" or "::1")
                    && Interlocked.Exchange(ref _insecureCookieTransportWarned, 1) == 0)
                {
                    var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger("Dastarkhwan.Startup");
                    logger.LogWarning(
                        "Plain-http request to non-localhost host {Host} while "
                        + "Identity:CookieSession:RequireSecure is true: browsers will not "
                        + "persist the Secure refresh cookie. Check TLS termination / forwarded headers.",
                        context.Request.Host.Host);
                }
                await next();
            });
        }
        app.UseHsts();
        // Security headers on every response — applied before CORS to avoid header ordering issues.
        app.UseSecurityHeaders();
        app.UseMiddleware<PlatformIngressGuardMiddleware>();
        // CORS must come BEFORE UseHttpsRedirection so OPTIONS preflights get CORS headers, not 307 redirects.
        app.UseCors("Default");
        app.UseHttpsRedirection();
        // Link previews + clean-address serving (D-144, 2027-01-02) sit
        // BEFORE authentication/authorization: a crawler or browser
        // navigation on a shop page path (/{slug}/…, custom-domain /…,
        // /t/{token}) is answered with the preview-tagged SPA shell built
        // from public data only, and old /s/{slug}/… / branch / alias
        // page links 301 to the clean tenant address — those page paths
        // have no API endpoint, so the fallback authorization policy
        // would otherwise 401 them. API calls (the SPA's
        // X-Requested-With fetch, non-crawler clients) pass through.
        app.UseMiddleware<SharePreviewMiddleware>();
        // Authenticate first, log platform traffic, then authorize each route. Rate limiting stays explicit below.
        app.UseAuthentication();
        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/platform"))
            {
                await next();
                return;
            }
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var platformAuth = await context.AuthenticateAsync("PlatformBearer");
            if (platformAuth.Succeeded && platformAuth.Principal is not null)
                context.User = platformAuth.Principal;
            try { await next(); }
            finally
            {
                var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Platform.SecurityAudit");
                var actor = context.User.FindFirst("sub")?.Value ?? "anonymous";
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var sensitive = HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method) ||
                    HttpMethods.IsPatch(context.Request.Method) || HttpMethods.IsDelete(context.Request.Method);
                if (sensitive || context.Response.StatusCode >= 400)
                    logger.LogWarning("Platform request audit: actor={Actor} method={Method} path={Path} status={StatusCode} elapsedMs={ElapsedMs}",
                        actor, context.Request.Method, context.Request.Path, context.Response.StatusCode, elapsed);
                else
                    logger.LogInformation("Platform request audit: actor={Actor} method={Method} path={Path} status={StatusCode} elapsedMs={ElapsedMs}",
                        actor, context.Request.Method, context.Request.Path, context.Response.StatusCode, elapsed);
            }
        });
        // FIX M1: throttle BEFORE tenant resolution so a flood of requests is turned away before any
        // tenant or membership lookup runs; authentication has already populated the user/IP partitions.
        app.UseRateLimiter();
        app.UseAuthorization();
        app.UseTenant();
        // OPS-02: tenant-id log scope for the endpoint leg (ids only).
        app.UseMiddleware<TenantLogScopeMiddleware>();
        // FIX H1: unconditional since 2026-12-21 (gating the request leg on
        // Access:Rls:Enabled hid platform membership + branch assignments in
        // the shipped flag-off posture). Must run after UseTenant so it sees the shop.
        app.UseRls();

        return app;
    }

    public static WebApplication MapPlatformRoutes(this WebApplication app)
    {
        // Platform host gating (decisions.md D-024): platform administration answers only on
        // dedicated hosts. Configuration is deliberately flexible about HOW the hosts are named,
        // but production stays fail-closed — no configured host, no platform routes:
        //   Platform:Hosts  — array, e.g. ["admin.example.com", "admin.internal:8443"]
        //   Platform:Host   — legacy single value; comma/semicolon-separated values also work
        //                     (env: Platform__Host=admin.example.com or Platform__Hosts__0=...)
        // Development convenience: with nothing configured, Development defaults to "localhost"
        // (any port, so launchSettings 5000/5001 both work). A host value without a port matches
        // any port; include a port to pin one. Production requests must also arrive through a configured
        // trusted proxy that supplies a validated X-Forwarded-Host; the proxy must replace client values.
        // Every platform route still requires the PlatformBearer scheme, a database permission check,
        // and (for login) password + TOTP.
        var platformHosts = ResolvePlatformHosts(app.Configuration, app.Environment);
        if (platformHosts.Count == 0)
        {
            app.Logger.LogWarning(
                "Platform routes are DISABLED: no platform host is configured. " +
                "Set Platform__Host=<admin-host> (or Platform__Hosts__0=<admin-host>) for this deployment to enable /platform/*.");
        }
        else
        {
            app.Logger.LogInformation("Platform routes enabled on host(s): {PlatformHosts}", string.Join(", ", platformHosts));
            var platform = app.MapGroup("/platform")
                .WithTags("Platform")
                .RequireHost(platformHosts.ToArray())
                .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = "PlatformBearer" })
                .RequireRateLimiting("platform.write");
            platform.MapPlatformAccess("/access", "/platform/access");
            // T4-03/T4-04: platform staff member list + orchestrated
            // staff creation, composed in Integration over Identity +
            // Access contracts (GET /platform/access/members,
            // POST /platform/staff).
            platform.MapPlatformStaff();
            platform.MapPlatformTenants("/tenants", "/platform/tenants");
            platform.MapPlatformSubscriptions();
            platform.MapPlatformDefaultPlan();
            platform.MapPlatformOrdersDataErasure();
            // D-127 (B-17/B-20): the read-only platform support surface
            // (tenant detail, store and order reads) and the operations
            // health aggregate — GET routes only, platform.support.read.
            platform.MapPlatformSupport();
            platform.MapPlatformStoreDomains();
            platform.MapPlatformOperations();
            // VER-02/VER-03: feature-flag management + module
            // inventory, inside the same host-restricted platform
            // group (platform.feature_flags.manage /
            // platform.support.read respectively).
            platform.MapPlatformFeatureFlags();
            platform.MapPlatformNotifications();
            platform.MapPlatformModules();
            // FA-DB-01: no pre-check platform scope here - each users
            // endpoint's RequireIdentityAdminOperation filter establishes
            // platform scope only after its operation check passes.
            platform.MapGroup("/users").MapPlatformIdentityUsers("", "/platform/users");
            platform.MapPlatformAuth("/auth");
        }

        return app;
    }

    private static IReadOnlyList<string> ResolvePlatformHosts(IConfiguration configuration, IHostEnvironment environment)
    {
        var hosts = new List<string>();
        void Add(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            foreach (var part in raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!hosts.Contains(part, StringComparer.OrdinalIgnoreCase))
                    hosts.Add(part);
        }

        foreach (var host in configuration.GetSection("Platform:Hosts").Get<string[]>() ?? Array.Empty<string>())
            Add(host);
        Add(configuration["Platform:Host"]);

        if (hosts.Count == 0 && environment.IsDevelopment())
        {
            hosts.Add("localhost");
            hosts.Add("127.0.0.1");
        }
        return hosts;
    }

    public static WebApplication MapApplicationEndpoints(this WebApplication app)
    {
        app.MapIdentity();
        app.MapIdentityRegistration();
        app.MapTenants();
        app.MapSubscription();
        app.MapStore();
        app.MapStoreDomainResolution();
        app.MapStoreQrValidation();
        app.MapStoreQrResolution();
        app.MapStorefront();
        app.MapCatalog();
        app.MapDelivery();
        app.MapPrinting();
        app.MapFeatureFlags();
        app.MapNotifications();
        app.MapPayments();
        app.MapOrders();
        app.MapOrdersPublic();
        app.MapOnboarding();
        app.MapOnboardingBusiness();
        app.MapAccess();
        app.MapBranchAccess();
        app.MapEmployees();
        // Media (D-1xx, completion A1): host-owned upload + file serving.
        app.MapMedia();

        return app;
    }

    public static WebApplication MapDevelopmentEndpoints(this WebApplication app)
    {
        if (app.Environment.IsDevelopment())
        {
            // Development-only sample endpoints: the two anonymous ones carry
            // AllowAnonymous explicitly so the fallback policy (N-13) keeps
            // their documented behaviour; they never exist outside Development.
            app.MapGet("/", () => "Identity + Tenant + Access sample host is running.")
                .AllowAnonymous();
            app.MapGet("/demo/public", () => "Anyone can read this.")
                .AllowAnonymous();
            app.MapGet("/demo/needs-login", () => "You are signed in.")
                .RequireAuthorization();
            app.MapGet("/demo/needs-users-read", async (CoreKit.Access.Contracts.IPermissionChecker checker, CancellationToken ct) =>
                    await checker.HasPlatformPermissionAsync(IdentityAccessPermissionNames.UsersRead, ct)
                        ? Results.Ok("You hold the identity.users.read permission.")
                        : Results.Forbid())
                .RequireAuthorization();
            app.MapGet("/demo/needs-tenant", (ICurrentTenant tenant) => $"You are acting inside tenant {tenant.RequiredId}.")
                .RequireAuthorization()
                .RequireTenant();
            app.MapPost("/demo/sale", () => "Sale recorded.")
                .RequireAuthorization()
                .RequireTenant()
                .RequireAccess("sales.create");
            app.MapPost("/demo/refund", () => "Refund issued.")
                .RequireAuthorization()
                .RequireTenant()
                .RequireAccess("sales.refund");
        }

        // Test-only endpoints that hand out account tokens: Development + explicit opt-in
        // (Dev:EnableTokenEndpoints=true) + loopback callers only.
        if (app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("Dev:EnableTokenEndpoints"))
        {
            // AllowAnonymous: the loopback endpoint filter below is this
            // surface's access control (Development + opt-in + loopback only);
            // the fallback policy must not replace it with bearer auth (N-13).
            var dev = app.MapGroup("/dev").AllowAnonymous();
            dev.AddEndpointFilter(async (ctx, next) =>
            {
                if (ctx.HttpContext.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip))
                    return await next(ctx);
                return Results.NotFound();
            });
            dev.MapGet("/verification-token", (string email, DevEmailInbox inbox) =>
                inbox.Get(email) is { } token ? Results.Ok(new { token }) : Results.NotFound());
            dev.MapGet("/password-reset-token", (string email, DevEmailInbox inbox) =>
                inbox.GetReset(email) is { } token ? Results.Ok(new { token }) : Results.NotFound());
        }

        return app;
    }
}
