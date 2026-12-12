using CoreKit.Access.Contracts;
using CoreKit.Access.Persistence;
using CoreKit.Access.Rls;
using CoreKit.Identity.Interfaces;
using CoreKit.Identity.Normalization;
using CoreKit.Identity.Persistence;
using CoreKit.Catalog.Persistence;
using CoreKit.Delivery.Persistence;
using CoreKit.Orders.Persistence;
using CoreKit.Identity.Seeding;
using CoreKit.Store.Persistence;
using CoreKit.Subscription.Persistence;
using CoreKit.Tenant.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dastarkhwan.Web.Composition;

/// <summary>
/// Startup orchestration for the Web host (D-032): the database gate, the CORS
/// configuration warning, and the opt-in initial-admin seed. These are the Program.cs
/// post-Build blocks, moved unchanged and in their original order.
/// </summary>
public static class StartupComposition
{
    /// <summary>
    /// Development migrates every module database in place. Any other environment is a
    /// hard gate: every database must be reachable with no pending migrations (migrations
    /// are a deployment step), and the platform TOTP key must be configured (IDN-01).
    /// </summary>
    public static async Task ValidateDatabaseAsync(this WebApplication app)
    {
        if (app.Environment.IsDevelopment())
        {
            using var scope = app.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<TenantDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<AccessDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<SubscriptionDbContext>().Database.MigrateAsync();
            // Delivery BEFORE Store/Orders: its Initial migration backfills
            // from the old Store/Orders delivery columns, which the later
            // Store/Orders migrations then drop.
            await scope.ServiceProvider.GetRequiredService<DeliveryDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<StoreDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<CatalogDbContext>().Database.MigrateAsync();
            await scope.ServiceProvider.GetRequiredService<OrdersDbContext>().Database.MigrateAsync();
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
                sp.GetRequiredService<SubscriptionDbContext>(),
                sp.GetRequiredService<DeliveryDbContext>(),
                sp.GetRequiredService<StoreDbContext>(),
                sp.GetRequiredService<CatalogDbContext>(),
                sp.GetRequiredService<OrdersDbContext>()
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
            if (string.IsNullOrWhiteSpace(app.Configuration["Identity:PlatformTotp:EncryptionKey"]))
            {
                throw new InvalidOperationException(
                    "Identity:PlatformTotp:EncryptionKey is required outside Development. Set Identity__PlatformTotp__EncryptionKey to a dedicated base64 32-byte key.");
            }

            // RLS startup gate (D-033, A-01/A-02): fail-closed when RequireInProduction is set,
            // warn clearly while pre-activation Enabled=false, and whenever RLS IS active on
            // PostgreSQL verify the runtime connection is NOT a superuser or BYPASSRLS role.
            var rlsOptions = sp.GetRequiredService<IOptions<RlsOptions>>().Value;
            if (rlsOptions.RequireInProduction && !rlsOptions.Enabled)
            {
                throw new InvalidOperationException(
                    "Access:Rls:Enabled must be true outside Development when Access:Rls:RequireInProduction is enabled (D-033 go-live gate).");
            }

            if (!rlsOptions.Enabled)
            {
                var startupLogger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Dastarkhwan.Startup");
                startupLogger.LogWarning(
                    "Access:Rls:Enabled is false; database-level row isolation is NOT active (D-033 go-live gate).");
            }
            else
            {
                var accessDb = sp.GetRequiredService<AccessDbContext>();
                if (accessDb.Database.IsNpgsql())
                {
                    await using var conn = accessDb.Database.GetDbConnection();
                    if (conn.State != System.Data.ConnectionState.Open)
                        await conn.OpenAsync();
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT rolsuper, rolbypassrls FROM pg_roles WHERE rolname = current_user";
                    await using var reader = await cmd.ExecuteReaderAsync();
                    if (await reader.ReadAsync() && (reader.GetBoolean(0) || reader.GetBoolean(1)))
                    {
                        throw new InvalidOperationException(
                            "Access:Rls:Enabled is true, but the PostgreSQL runtime role has superuser or BYPASSRLS privileges, which bypasses row-level security. Connect as the restricted runtime role (e.g. dastarkhwan_app).");
                    }
                }
            }
        }
    }

    /// <summary>FIX (low): an empty origin list blocks every browser in production, and nothing said so.</summary>
    public static WebApplication LogCorsConfigurationWarning(this WebApplication app, string[] allowedOrigins)
    {
        if (!app.Environment.IsDevelopment() && allowedOrigins.Length == 0)
        {
            var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Dastarkhwan.Startup");
            startupLogger.LogWarning(
                "Cors:AllowedOrigins is empty. Browsers will be blocked by CORS. Ignore this only if the API is used by non-browser clients.");
        }

        return app;
    }

    /// <summary>
    /// Security: seeding only runs when explicitly opted-in (Enabled = true).
    /// NEVER enable in Production appsettings; gate via env-var Identity__Seed__Enabled=true
    /// only during the initial deployment ceremony, then remove it.
    /// </summary>
    public static async Task SeedInitialAdminAsync(this WebApplication app)
    {
        var seedOptions = app.Configuration.GetSection("Identity:Seed").Get<IdentitySeedOptions>();
        if (seedOptions is { Enabled: true } && !string.IsNullOrWhiteSpace(seedOptions.AdminEmail))
        {
            // RLS system scope (RLS plan §5): bootstrap writes platform-scope
            // Access rows. RlsContext is registered only when Access:Rls:Enabled
            // is true, so GetService returns null while the flag is off and this
            // path runs identically.
            using var _ = app.Services.GetService<RlsContext>()?.EnterSystem();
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
    }
}
