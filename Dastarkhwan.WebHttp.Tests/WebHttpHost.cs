using CoreKit.Access.Persistence;
using CoreKit.Catalog.Persistence;
using CoreKit.Delivery.Persistence;
using CoreKit.Payments.Persistence;
using CoreKit.Printing.Persistence;
using CoreKit.FeatureFlags.Persistence;
using CoreKit.Identity.Persistence;
using CoreKit.Notifications.Persistence;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Persistence;
using CoreKit.Subscription.Persistence;
using CoreKit.Tenant.Persistence;
using Dastarkhwan.Integration;
using Dastarkhwan.Web.Composition;
using Dastarkhwan.Web.Configuration;
using Dastarkhwan.Web.Deployment;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Theme C (QA-1, D-061): boots the REAL Web pipeline over real HTTP.
///
/// Harness choice — the manual host (brief route (b)), not WebApplicationFactory:
/// Microsoft.AspNetCore.Mvc.Testing 10.0.0 RESTORES in this environment (verified
/// against a scratch project), but the factory boots the unmodified Program.cs,
/// whose startup gate (<c>ValidateDatabaseAsync</c>) MIGRATES every module database
/// in Development. The module migrations are Npgsql migrations and several carry
/// raw PostgreSQL SQL (e.g. Subscription's
/// <c>CREATE UNIQUE INDEX ... ON subscription."SUB_ManualPayments" (upper(...))</c>),
/// so they cannot execute on the SQLite contexts this suite substitutes; the
/// non-Development gate instead demands zero pending migrations, which is equally
/// unreachable without running them. The factory offers no supported seam to skip
/// or replace that startup step, so route (a) is infeasible for this host.
///
/// This host therefore replicates Program.cs's exact sequence against the SAME
/// public composition methods Program itself calls (D-032), with exactly two
/// test-only substitutions, both made BEFORE the provider is built:
///   1. every module DbContext registration is removed and re-registered on
///      SQLite (one temp file per context — the suites' proven provider), and
///   2. the Development MigrateAsync gate is replaced by EnsureCreated per
///      context, the schema path every module suite already proves on SQLite.
/// Everything else — service registrations and their order, startup steps
/// (initial-admin seed, tenant-role reconciliation), middleware order, endpoint
/// mapping, rate-limit policies — is the production composition, unchanged.
/// No production code was modified for this suite.
/// </summary>
public sealed class WebHttpHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _directory;

    private WebHttpHost(WebApplication app, string directory, HttpClient client)
    {
        _app = app;
        _directory = directory;
        Client = client;
    }

    public HttpClient Client { get; }

    public IServiceProvider Services => _app.Services;

    /// <param name="configurationOverrides">Optional per-test configuration
    /// overrides, applied over <see cref="TestConfiguration"/> — for tests that
    /// need a production value the shared test configuration deliberately
    /// relaxes (e.g. the identity-auth rate-limit test, N-3/D-068, restores the
    /// production Identity:RateLimit permit limit on its own host).</param>
    public static async Task<WebHttpHost> StartAsync(
        IReadOnlyDictionary<string, string?>? configurationOverrides = null)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "dastarkhwan-webhttp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development,
            ContentRootPath = FindWebProjectDirectory(),
            ApplicationName = "Dastarkhwan.Web",
        });
        // H-2: same DI validation Program.cs pins in Development, so
        // this host (Development) fails at Build on captive/unresolvable
        // registrations exactly as the owner's Development run does.
        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateScopes = true;
            options.ValidateOnBuild = true;
        });
        var configuration = TestConfiguration(directory);
        if (configurationOverrides is not null)
            foreach (var (key, value) in configurationOverrides)
                configuration[key] = value;
        builder.Configuration.AddInMemoryCollection(configuration);
        // Program.cs centralized-configuration guard, after test
        // overrides so the guard sees the effective configuration.
        builder.AddCentralizedConfiguration();
        // Kestrel cannot bind a dynamic port to "localhost"; reserve one free
        // loopback port and bind it on both loopback families. The client then
        // addresses the host as "localhost" — the name the Development platform
        // host gate (D-024) answers to — on that same port.
        var port = ReserveLoopbackPort();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}", $"http://[::1]:{port}");

        // Program.cs's registration sequence, verbatim (D-032 composition root).
        var allowedOrigins = builder.AddWebPlatformServices();
        builder.AddCoreKitModules();
        builder.AddRateLimiting();
        builder.AddHostInfrastructure();
        builder.Services.AddProductPermissions();

        // Test substitution 1: SQLite contexts (see class remarks).
        ReplaceModuleDbContextsWithSqlite(builder.Services, directory);

        var app = builder.Build();

        // Test substitution 2: EnsureCreated in place of the Development
        // MigrateAsync gate (see class remarks). The remaining startup steps
        // are Program.cs's own, in Program.cs's order.
        using (var scope = app.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            await sp.GetRequiredService<IdentityDbContext>().Database.EnsureCreatedAsync();
            await sp.GetRequiredService<TenantDbContext>().Database.EnsureCreatedAsync();
            await sp.GetRequiredService<AccessDbContext>().Database.EnsureCreatedAsync();
            await sp.GetRequiredService<SubscriptionDbContext>().Database.EnsureCreatedAsync();
            await sp.GetRequiredService<StoreDbContext>().Database.EnsureCreatedAsync();
            await sp.GetRequiredService<CatalogDbContext>().Database.EnsureCreatedAsync();
            await sp.GetRequiredService<OrdersDbContext>().Database.EnsureCreatedAsync();
            await sp.GetRequiredService<DeliveryDbContext>().Database.EnsureCreatedAsync();
            await sp.GetRequiredService<PaymentsDbContext>().Database.EnsureCreatedAsync();
            await sp.GetRequiredService<PrintingDbContext>().Database.EnsureCreatedAsync();
            await sp.GetRequiredService<FeatureFlagsDbContext>().Database.EnsureCreatedAsync();
            await sp.GetRequiredService<NotificationsDbContext>().Database.EnsureCreatedAsync();
        }
        app.LogCorsConfigurationWarning(allowedOrigins);
        await app.SeedInitialAdminAsync();
        await app.Services.ReconcileTenantRolesAsync();

        // Program.cs's pipeline/mapping sequence, verbatim.
        app.MapHealthEndpoints();
        app.MapPublicRuntimeConfig();
        app.UseCoreKitPipeline();
        app.MapPlatformRoutes();
        app.MapApplicationEndpoints();
        app.MapTlsAsk();
        app.MapDevelopmentEndpoints();

        await app.StartAsync();

        // Bounded client: a hung endpoint fails the test in 30s instead of
        // HttpClient's 100s default stacking across the suite.
        var client = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}"), Timeout = TimeSpan.FromSeconds(30) };
        return new WebHttpHost(app, directory, client);
    }

    private static int ReserveLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    /// <summary>
    /// Throwaway test configuration. Development relaxes the startup guards and
    /// email is the Console sender (tokens land in the host's DevEmailInbox).
    /// The JWT key is a test-only value that satisfies Identity's strength and
    /// placeholder rules (32+ bytes, varied, no known placeholder phrase).
    /// Identity:RateLimit is raised (never disabled) so the seed flow's handful
    /// of register/verify/login calls cannot trip the per-IP auth limiter by
    /// construction; the store.public policy under test in the rate-limit suite
    /// is NOT touched. The platform admin seed uses Program.cs's own opt-in
    /// seeding path (Identity:Seed) with test-only credentials.
    ///
    /// Two further pins keep the suite independent of shipped Development
    /// posture (CI #521/#527 webhttp red, root-caused 2026-12-16):
    ///  • CookieSession CrossSite/RequireSecure are pinned OFF. A local
    ///    Development file may enable CrossSite (SameSite=None + Secure)
    ///    for opt-in split-origin dev (e2b65d8, owner live failure
    ///    2026-12-15; shipped example defaults it false for the Vite
    ///    proxy); this harness boots Development from the Web content
    ///    root, so it silently inherited that posture and the cookie-contract
    ///    tests asserting the production SameSite=Lax shape failed. The
    ///    harness asserts the production contract over plain-http loopback;
    ///    CrossSite mode itself is pinned by CrossSiteCookieSessionHttpTests
    ///    on its own host with explicit overrides.
    ///  • ConnectionStrings:Default is pinned to a throwaway local
    ///    value that is never connected to (every module context is
    ///    swapped to SQLite below). Several modules refuse registration
    ///    on an empty connection string; the harness previously
    ///    inherited a local one from the shipped
    ///    appsettings.Development.json, deleted in the centralized
    ///    configuration program (2026-12-21) in favour of User Secrets
    ///    — which CI does not have, so every host-booting test failed
    ///    there while sandbox runs stayed green on developer
    ///    user-secrets. The pin makes the suite self-contained again
    ///    (same precedent as Integration's SubscriptionCompositionTests).
    ///  • The tenant.write permit limit is raised (never disabled): the
    ///    shared-fixture tenant legitimately makes more than the production
    ///    20 writes/minute across the collection's classes, so whichever
    ///    class ran late in the window failed with 429 instead of exercising
    ///    the route under test. No test asserts the tenant.write ceiling;
    ///    the dedicated rate-limit suites restore production values on
    ///    their own hosts.
    /// </summary>
    private static Dictionary<string, string?> TestConfiguration(string directory) => new()
    {
        ["ConnectionStrings:Default"] = "Host=localhost;Database=dastarkhwan_webhttp",
        ["Identity:Jwt:SigningKey"] = "webhttp-harness-jwt-key-9f2c7a41e5b83d06a1f4c7e902b5d8a3f6c1e4",
        ["Identity:PlatformTotp:EncryptionKey"] = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
        ["Identity:Seed:Enabled"] = "true",
        ["Identity:Seed:AdminEmail"] = WebHttpSeed.PlatformAdminEmail,
        ["Identity:Seed:AdminPassword"] = WebHttpSeed.PlatformAdminPassword,
        ["Identity:Seed:AdminMobile"] = "03009998887",
        // AUTH-PL-04: production seeding forces a password change; the
        // harness admin is a throwaway fixture, so it opts out explicitly.
        ["Identity:Seed:MustChangePassword"] = "false",
        ["Identity:RateLimit:PermitLimit"] = "100",
        ["Identity:CookieSession:CrossSite"] = "false",
        ["Identity:CookieSession:RequireSecure"] = "false",
        // Mailpit is the developer's Development email sink
        // (appsettings.Development.example.json). The harness asserts the
        // Console posture (tokens land in DevEmailInbox), so it pins the
        // provider instead of inheriting a local Mailpit setting.
        ["Email:Provider"] = "Console",
        ["RateLimiting:TenantWritePermitLimit"] = "1000",
        ["Media:StoragePath"] = Path.Combine(directory, "media"),
        ["Logging:LogLevel:Default"] = "Warning",
        ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Warning",
    };

    private static void ReplaceModuleDbContextsWithSqlite(IServiceCollection services, string directory)
    {
        Replace<IdentityDbContext>(services, Path.Combine(directory, "identity.db"));
        Replace<TenantDbContext>(services, Path.Combine(directory, "tenant.db"));
        // AccessDbContext's model carries a CHECK constraint written with
        // PostgreSQL's chr() (AccessDbContext.cs, CK_ACCESS_AuditEntries_Actor);
        // SQLite has no chr(). The Access suite's own answer is an interceptor
        // registering chr as a SQLite function on every opened connection —
        // the same precedent is applied here, to this context only.
        Replace<AccessDbContext>(services, Path.Combine(directory, "access.db"),
            options => options.AddInterceptors(new RegisterSqliteChrFunction()));
        Replace<SubscriptionDbContext>(services, Path.Combine(directory, "subscription.db"));
        Replace<StoreDbContext>(services, Path.Combine(directory, "store.db"));
        Replace<CatalogDbContext>(services, Path.Combine(directory, "catalog.db"));
        // D-115 (N-05): Orders joins the harness on the same terms — before
        // this, the Orders endpoints were mapped against an Npgsql context
        // with no reachable database, so no Orders route could execute here.
        Replace<OrdersDbContext>(services, Path.Combine(directory, "orders.db"));
        // H-07: Delivery + Payments join the harness (all ten contexts with Printing),
        // so delivery board and COD routes execute over real HTTP here.
        Replace<DeliveryDbContext>(services, Path.Combine(directory, "delivery.db"));
        Replace<PaymentsDbContext>(services, Path.Combine(directory, "payments.db"));
        // D-173: Printing joins the harness (all ten contexts).
        Replace<PrintingDbContext>(services, Path.Combine(directory, "printing.db"));
        // VER-02: FeatureFlags joins the harness (all eleven contexts).
        Replace<FeatureFlagsDbContext>(services, Path.Combine(directory, "flags.db"));
        // Notifications joins too (all twelve contexts): its push
        // dispatch worker polls this context from a hosted service, so
        // leaving it on Npgsql made every host boot attempt real
        // PostgreSQL connections to the pinned throwaway string
        // (connection-refused retry noise in CI, and a silent
        // dependency on a developer database locally).
        Replace<NotificationsDbContext>(services, Path.Combine(directory, "notifications.db"));
    }

    /// <summary>The Access.Tests precedent (AccessBackgroundContextTests):
    /// registers PostgreSQL's chr(int) as a SQLite user function so the Access
    /// model's CHECK constraint can be created and evaluated on SQLite.</summary>
    private sealed class RegisterSqliteChrFunction : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
            => Register(connection);

        public override Task ConnectionOpenedAsync(
            DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Register(connection);
            return Task.CompletedTask;
        }

        private static void Register(DbConnection connection)
        {
            if (connection is SqliteConnection sqlite)
                sqlite.CreateFunction("chr", (int code) => char.ConvertFromUtf32(code), isDeterministic: true);
        }
    }

    /// <summary>
    /// Removes every descriptor the module's own Add* method registered for the
    /// context and re-registers the context on SQLite. The removal rule is
    /// deliberately wider than the four obvious service types: AddDbContextPool
    /// also registers EF-internal per-context services (IDbContextPool&lt;T&gt;,
    /// IScopedDbContextLease&lt;T&gt;, …) whose singleton lifetimes capture the
    /// original options registration — leaving them behind makes the provider
    /// fail validation ("cannot consume scoped DbContextOptions from singleton
    /// IDbContextPool"). So: the context type itself, plus every EF-namespaced
    /// generic service keyed by it (its options, pooled factory, pool, lease
    /// and options configurations). Nothing in production code resolves any of
    /// these directly (verified by grep), and EF re-registers its internals
    /// for the replacement registration.
    /// </summary>
    private static void Replace<TContext>(
        IServiceCollection services, string file, Action<DbContextOptionsBuilder>? configure = null)
        where TContext : DbContext
    {
        var doomed = services.Where(d => IsContextService(d.ServiceType, typeof(TContext))).ToList();
        foreach (var descriptor in doomed)
            services.Remove(descriptor);

        services.AddDbContext<TContext>(options =>
        {
            options.UseSqlite($"Data Source={file}");
            configure?.Invoke(options);
        });
    }

    private static bool IsContextService(Type serviceType, Type contextType)
    {
        if (serviceType == contextType)
            return true;
        if (!serviceType.IsGenericType || !serviceType.GetGenericArguments().Contains(contextType))
            return false;
        return serviceType.Namespace is not null &&
            serviceType.Namespace.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal);
    }

    private static string FindWebProjectDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Web", "Dastarkhwan.Web.csproj")))
            dir = dir.Parent;
        if (dir is null)
            throw new InvalidOperationException(
                $"Could not locate the repository root above '{AppContext.BaseDirectory}'.");
        return Path.Combine(dir.FullName, "Dastarkhwan.Web");
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await _app.StopAsync(stopTimeout.Token);
        await _app.DisposeAsync();
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* best effort: temp files are per-run and disposable */ }
        catch (UnauthorizedAccessException) { /* best effort, as above */ }
    }
}

/// <summary>The fixed seed identities for the suite. Every value is test-only,
/// unique to this suite, and never a real credential.</summary>
public static class WebHttpSeed
{
    public const string PlatformAdminEmail = "webhttp.platform@example.com";
    public const string PlatformAdminPassword = "WebHttp!Platform-2026";

    public const string TenantAEmail = "webhttp.tenant.a@example.com";
    public const string TenantAPassword = "WebHttp!TenantA-2026";
    public const string TenantAMobile = "03001110001";
    public const string TenantABusinessName = "WebHttp Spice House";
    public const string PublicSlug = "webhttp-spice-house";

    public const string TenantBEmail = "webhttp.tenant.b@example.com";
    public const string TenantBPassword = "WebHttp!TenantB-2026";
    public const string TenantBMobile = "03001110002";
    public const string TenantBBusinessName = "WebHttp Draft Cafe";
    public const string DraftSlug = "webhttp-draft-cafe";

    public const string UnknownSlug = "webhttp-no-such-store";
}
