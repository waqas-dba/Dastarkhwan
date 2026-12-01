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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Net;

var builder = WebApplication.CreateBuilder(args);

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
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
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
    .On<AccessDbContext>());

builder.Services.AddDastarkhwanIntegration();
builder.Services.AddDastarkhwanOnboarding();
builder.Services.AddTenantRateLimiting(builder.Configuration);
builder.Services.AddAccessRateLimiting();
builder.Services.AddHostedService<ForwardedHeadersStartupCheck>();
builder.Services.AddEmailSender();

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddSingleton<DevEmailInbox>();
}

builder.Services.AddAccessPermissions(p =>
{
    p.Add("sales.create", "Ring up a sale");
    p.Add("sales.refund", "Refund a sale");
    p.Add("products.view", "See products");
    p.Add("products.manage", "Create and edit products");
    p.AddRoleTemplate(
        "Manager", "Runs the shop day to day",
        "sales.create", "sales.refund", "products.view", "products.manage",
        AccessPermissionNames.RolesRead, AccessPermissionNames.AssignmentsRead, AccessPermissionNames.AssignmentsManage);
    p.AddRoleTemplate("Cashier", "Rings up sales", "sales.create", "products.view");
});

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.MigrateAsync();
    await scope.ServiceProvider.GetRequiredService<TenantDbContext>().Database.MigrateAsync();
    await scope.ServiceProvider.GetRequiredService<AccessDbContext>().Database.MigrateAsync();
}
else
{
    using var scope = app.Services.CreateScope();
    var sp = scope.ServiceProvider;
    foreach (var context in new DbContext[]
    {
        sp.GetRequiredService<IdentityDbContext>(),
        sp.GetRequiredService<TenantDbContext>(),
        sp.GetRequiredService<AccessDbContext>()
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
    await scope.ServiceProvider.SeedIdentityAsync();

    var userRepo = scope.ServiceProvider.GetRequiredService<IUserRepository>();
    var seededUser = await userRepo.FindByNormalizedEmailAsync(
        IdentityNormalizer.NormalizeEmail(seedOptions.AdminEmail));
    if (seededUser is not null)
    {
        var bootstrap = scope.ServiceProvider.GetRequiredService<IAccessBootstrap>();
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
                access.Database.CanConnectAsync(timeout.Token));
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

app.UseForwardedHeaders();
app.UseHsts();
// Security headers on every response — applied before CORS to avoid header ordering issues.
app.UseSecurityHeaders();
// CORS must come BEFORE UseHttpsRedirection so OPTIONS preflights get CORS headers, not 307 redirects.
app.UseCors("Default");
app.UseHttpsRedirection();
app.UsePlatformExceptionHandler();
// UseIdentity = UseAuthentication + UseAuthorization (rate-limiter moved to explicit call below).
app.UseIdentity();
// FIX M1: throttle BEFORE tenant resolution so a flood of requests is turned away before any
// tenant or membership lookup runs. (The rate-limit policies no longer depend on ICurrentTenant.)
app.UseRateLimiter();
app.UseTenant();
// FIX H1: a no-op unless Access:Rls:Enabled is true. Must run after UseTenant so it sees the shop.
app.UseRls();

app.MapIdentity();
app.MapIdentityRegistration();
app.MapTenants();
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

