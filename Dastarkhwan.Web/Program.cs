using CoreKit.Access.Constants;
using CoreKit.Access.Contracts;
using CoreKit.Access.Endpoints;
using CoreKit.Access.Extensions;
using CoreKit.Access.Persistence;
using CoreKit.Access.Rls;
using CoreKit.Identity.Constants;
using CoreKit.Identity.Endpoints;
using CoreKit.Identity.Extensions;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Normalization;
using CoreKit.Identity.Outbox;
using CoreKit.Identity.Persistence;
using CoreKit.Identity.Seeding;
using CoreKit.Identity.Services;
using CoreKit.Subscription.Persistence;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Endpoints;
using CoreKit.Tenant.Extensions;
using CoreKit.Tenant.Persistence;
using Dastarkhwan.Integration;
using Dastarkhwan.Integration.Endpoints;
using Dastarkhwan.Web.Configuration;
using Dastarkhwan.Web.Middleware;
using Dastarkhwan.Web.Email;
using Dastarkhwan.Web.ErrorHandling;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Net;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddEnvironmentVariableExpansion();

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
builder.Services.AddCors(options =>
{
    options.AddPolicy("Default", policy =>
    {
        if (builder.Environment.IsDevelopment() && allowedOrigins.Length == 0)
        {
            policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
        }
        else
        {
            foreach (var origin in allowedOrigins)
                policy.WithOrigins(origin);
            policy.AllowAnyMethod().AllowAnyHeader();
        }
    });
});

builder.Services.AddHttpsRedirection(options =>
{
    options.RedirectStatusCode = StatusCodes.Status307TemporaryRedirect;
    options.HttpsPort = null;
});
builder.Services.AddHsts(options =>
{
    options.MaxAge = TimeSpan.FromDays(90);
    options.IncludeSubDomains = true;
});

var knownProxies = builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? Array.Empty<string>();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    foreach (var proxy in knownProxies)
    {
        if (System.Net.IPAddress.TryParse(proxy, out var address))
        {
            options.KnownProxies.Add(address);
        }
        else if (System.Net.IPNetwork.TryParse(proxy, out var network))
        {
            options.KnownIPNetworks.Add(network);
        }
    }
});

builder.Services.AddHttpClient();
builder.Services.AddIdentity(builder.Configuration);
builder.Services.AddIdentityRegistration(builder.Configuration);

builder.Services.AddProblemDetails();

builder.Services.AddIdentitySeeding(builder.Configuration);
builder.Services.AddHostedService<IdentityTokenRetentionService>();
builder.Services.AddIdentityOutboxRetention();
builder.Services.AddTenant(builder.Configuration);
builder.Services.AddAccess(builder.Configuration);

// FIX H1: Row-level security is now wired, but it only does anything when Access:Rls:Enabled is true
// (default false, so nothing changes until you decide to turn it on).
builder.Services.AddAccessRls(builder.Configuration, rls => rls
    .On<IdentityDbContext>()
    .On<TenantDbContext>()
    .On<AccessDbContext>()
    .On<SubscriptionDbContext>());

builder.Services.AddDastarkhwanIntegration(builder.Configuration);
builder.Services.AddDastarkhwanOnboarding();
builder.Services.AddTenantRateLimiting(builder.Configuration);
builder.Services.AddAccessRateLimiting();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("platform.auth", context => RateLimitPartition.GetFixedWindowLimiter(
        $"platform-auth:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}", _ => new FixedWindowRateLimiterOptions
        { PermitLimit = 8, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("platform.write", context => RateLimitPartition.GetFixedWindowLimiter(
        $"platform-write:{context.User.FindFirst("sub")?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}", _ => new FixedWindowRateLimiterOptions
        { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
builder.Services.AddHostedService<ForwardedHeadersStartupCheck>();
builder.Services.AddEmailSender();

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddSingleton<DevEmailInbox>();
}

builder.Services.AddAccessPermissions(p =>
{
    p.Add("sales.create", "Ring up a sale", AccessPermissionScope.TenantOnly);
    p.Add("sales.refund", "Refund a sale", AccessPermissionScope.TenantOnly);
    p.Add("products.view", "See products", AccessPermissionScope.Both, platformAdministratorGrant: true);
    p.Add("products.manage", "Create and edit products", AccessPermissionScope.TenantOnly);
    // Operational permissions for the future Orders/Kitchen/Billing modules. They are registered
    // now (TenantOnly) so tenant owners can tailor roles ahead of those modules; no endpoint
    // enforces them yet.
    p.Add("orders.view", "See orders", AccessPermissionScope.TenantOnly);
    p.Add("orders.create", "Create orders", AccessPermissionScope.TenantOnly);
    p.Add("orders.update", "Change orders", AccessPermissionScope.TenantOnly);
    p.Add("kitchen.view", "See the kitchen queue", AccessPermissionScope.TenantOnly);
    p.Add("kitchen.update", "Update kitchen item status", AccessPermissionScope.TenantOnly);
    p.Add("tables.view", "See tables", AccessPermissionScope.TenantOnly);
    p.Add("tables.manage", "Create and edit tables", AccessPermissionScope.TenantOnly);
    p.Add("billing.view", "See bills and invoices", AccessPermissionScope.TenantOnly);
    p.Add("discounts.approve", "Approve discounts above the standard limit", AccessPermissionScope.TenantOnly);
    p.Add("payments.confirm", "Confirm a payment was received", AccessPermissionScope.TenantOnly);
    p.AddRoleTemplate(
        "Manager", "Runs the shop day to day",
        "sales.create", "sales.refund", "products.view", "products.manage",
        "orders.view", "tables.manage", "discounts.approve",
        "tenants.members.read", "tenants.settings.read",
        AccessPermissionNames.RolesRead, AccessPermissionNames.AssignmentsRead, AccessPermissionNames.AssignmentsManage);
    p.AddRoleTemplate("Cashier", "Rings up sales", "sales.create", "products.view", "billing.view", "payments.confirm");
    p.AddRoleTemplate(
        "Waiter", "Serves tables and takes orders",
        "orders.view", "orders.create", "orders.update", "tables.view", "products.view");
    p.AddRoleTemplate(
        "Kitchen", "Works the kitchen queue",
        "kitchen.view", "kitchen.update", "orders.view", "products.view");
    p.AddRoleTemplate(
        "Owner", "Tenant owner with full tenant management and business access",
        "sales.create", "sales.refund", "products.view", "products.manage",
        AccessPermissionNames.RolesRead, AccessPermissionNames.RolesManage,
        AccessPermissionNames.AssignmentsRead, AccessPermissionNames.AssignmentsManage,
        AccessPermissionNames.AuditRead);
});

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.MigrateAsync();
    await scope.ServiceProvider.GetRequiredService<TenantDbContext>().Database.MigrateAsync();
    await scope.ServiceProvider.GetRequiredService<AccessDbContext>().Database.MigrateAsync();
    await scope.ServiceProvider.GetRequiredService<SubscriptionDbContext>().Database.MigrateAsync();
}
else
{
    using var scope = app.Services.CreateScope();
    var sp = scope.ServiceProvider;
    foreach (var context in new DbContext[]
    {
        sp.GetRequiredService<IdentityDbContext>(),
        sp.GetRequiredService<TenantDbContext>(),
        sp.GetRequiredService<AccessDbContext>(),
        sp.GetRequiredService<SubscriptionDbContext>()
    })
    {
        if (!await context.Database.CanConnectAsync())
        {
            throw new InvalidOperationException(
                $"Database for {context.GetType().Name} is not reachable. Apply migrations as a deployment step before starting the application.");
        }

        var pendingMigrations = await context.Database.GetPendingMigrationsAsync();
        if (pendingMigrations.Any())
        {
            var logger = sp.GetRequiredService<ILogger<Program>>();
            logger.LogError("Database {Context} has pending migrations: {Migrations}. Apply migrations before starting in production.",
                context.GetType().Name, string.Join(", ", pendingMigrations));
            throw new InvalidOperationException(
                $"Database for {context.GetType().Name} has pending migrations: {string.Join(", ", pendingMigrations)}. Apply migrations as a deployment step before starting the application.");
        }
    }

    // Platform MFA secrets must not fall back to a key derived from the JWT signing key outside
    // Development (IDN-01): one leaked key must never both forge tokens and decrypt TOTP seeds.
    if (string.IsNullOrWhiteSpace(builder.Configuration["Identity:PlatformTotp:EncryptionKey"]))
    {
        throw new InvalidOperationException(
            "Identity:PlatformTotp:EncryptionKey is required outside Development. Set Identity__PlatformTotp__EncryptionKey to a dedicated base64 32-byte key.");
    }
}

// FIX (low): an empty origin list blocks every browser in production, and nothing said so.
if (!app.Environment.IsDevelopment() && allowedOrigins.Length == 0)
{
    var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Dastarkhwan.Startup");
    startupLogger.LogWarning(
        "Cors:AllowedOrigins is empty. Browsers will be blocked by CORS. Ignore this only if the API is used by non-browser clients.");
}

var seedOptions = builder.Configuration.GetSection("Identity:Seed").Get<IdentitySeedOptions>();
// Security: seeding only runs when explicitly opted-in (Enabled = true).
// NEVER enable in Production appsettings; gate via env-var Identity__Seed__Enabled=true
// only during the initial deployment ceremony, then remove it.
if (seedOptions is { Enabled: true } && !string.IsNullOrWhiteSpace(seedOptions.AdminEmail))
{
    using var scope = app.Services.CreateScope();
    var bootstrap = scope.ServiceProvider.GetRequiredService<IAccessBootstrap>();
    if (await bootstrap.IsInitialPlatformAdminBootstrapAvailableAsync())
    {
        await scope.ServiceProvider.SeedIdentityAsync();

        var userRepo = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        var seededUser = await userRepo.FindByNormalizedEmailAsync(
            IdentityNormalizer.NormalizeEmail(seedOptions.AdminEmail));
        if (seededUser is not null)
            await bootstrap.BootstrapInitialPlatformAdminAsync(seededUser.Id);
    }
}

await app.Services.ReconcileTenantRolesAsync();

app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));

// FIX (low): unauthenticated and previously made three sequential database round-trips on every call.
// The answer is cached briefly (5s when healthy, 1s when unhealthy) and all probes run concurrently,
// failing closed to 503 on any database or timeout error instead of throwing 500.
app.MapGet("/health/ready", async (
    IMemoryCache cache,
    IdentityDbContext identity,
    TenantDbContext tenant,
    AccessDbContext access,
    SubscriptionDbContext subscription,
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
                subscription.Database.CanConnectAsync(timeout.Token));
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

    return reachable ? Results.Ok(new { status = "ready" }) : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
});

// Preserve the network peer before trusted forwarded headers replace it with the client address.
app.UseMiddleware<PlatformIngressCaptureMiddleware>();
app.UseForwardedHeaders();
app.UseHsts();
// Security headers on every response — applied before CORS to avoid header ordering issues.
app.UseSecurityHeaders();
app.UseMiddleware<PlatformIngressGuardMiddleware>();
// CORS must come BEFORE UseHttpsRedirection so OPTIONS preflights get CORS headers, not 307 redirects.
app.UseCors("Default");
app.UseHttpsRedirection();
app.UsePlatformExceptionHandler();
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
// FIX H1: a no-op unless Access:Rls:Enabled is true. Must run after UseTenant so it sees the shop.
app.UseRls();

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
var platformHosts = ResolvePlatformHosts(builder.Configuration, app.Environment);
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
    platform.MapPlatformTenants("/tenants", "/platform/tenants");
    platform.MapPlatformSubscriptions();
    platform.MapGroup("/users").UsePlatformScope().MapPlatformIdentityUsers("", "/platform/users");
    platform.MapPlatformAuth("/auth");
}

static IReadOnlyList<string> ResolvePlatformHosts(IConfiguration configuration, IHostEnvironment environment)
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
        hosts.Add("localhost");
    return hosts;
}

app.MapIdentity();
app.MapIdentityRegistration();
app.MapTenants();
app.MapSubscription();
app.MapOnboarding();
app.MapOnboardingBusiness();
app.MapAccess();

if (app.Environment.IsDevelopment())
{
    app.MapGet("/", () => "Identity + Tenant + Access sample host is running.");
    app.MapGet("/demo/public", () => "Anyone can read this.");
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
if (app.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Dev:EnableTokenEndpoints"))
{
    var dev = app.MapGroup("/dev");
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

app.Run();

