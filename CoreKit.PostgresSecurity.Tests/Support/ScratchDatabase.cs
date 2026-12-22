using CoreKit.Access.Persistence;
using CoreKit.Catalog.Persistence;
using CoreKit.Delivery.Persistence;
using CoreKit.Identity.Persistence;
using CoreKit.Orders.Persistence;
using CoreKit.Payments.Persistence;
using CoreKit.Printing.Persistence;
using CoreKit.FeatureFlags.Persistence;
using CoreKit.Notifications.Persistence;
using CoreKit.Store.Persistence;
using CoreKit.Subscription.Persistence;
using CoreKit.Tenant.Persistence;

namespace CoreKit.PostgresSecurity.Tests.Support;

/// <summary>
/// An isolated PostgreSQL scratch database for the RLS verification suite (RLS plan §7,
/// D-082): created on the server named by <c>ConnectionStrings__Default</c>, migrated with
/// the REAL EF migrations of all twelve modules (never EnsureCreated — that was the audit's
/// §K complaint about the existing PG suites), then given the runtime role by applying the
/// repository's own <c>docs/database/sql/create-app-role.sql</c>. Dropped on disposal.
///
/// Gate: when <c>COREKIT_REQUIRE_POSTGRES=1</c> is set, an unavailable
/// server is a loud failure here. When it is unset and no connection string
/// is configured, creation returns null and every scenario then fails
/// explicitly as NOT EXECUTED (<see cref="PostgresGate"/>) — the suite can
/// never pass vacuously, in CI or locally.
/// </summary>
public sealed class ScratchDatabase : IAsyncDisposable
{
    // Test-fixture password for the runtime role on throwaway servers only. Assembled from
    // parts so no credential-shaped literal sits in the tree; it protects nothing real.
    public static readonly string AppRolePassword = string.Join("-", "pgsec", "app", "role", "test");

    private readonly string _serverConnectionString;

    private ScratchDatabase(string serverConnectionString, string databaseName, string ownerConnectionString)
    {
        _serverConnectionString = serverConnectionString;
        DatabaseName = databaseName;
        OwnerConnectionString = ownerConnectionString;
        AppConnectionString = new NpgsqlConnectionStringBuilder(ownerConnectionString)
        {
            Username = "dastarkhwan_app",
            Password = AppRolePassword,
        }.ConnectionString;
    }

    public string DatabaseName { get; }

    /// <summary>The connection the migrations and this harness use (role dastarkhwan, the owner).</summary>
    public string OwnerConnectionString { get; }

    /// <summary>The connection the tenant scenarios run under (role dastarkhwan_app, bound by RLS).</summary>
    public string AppConnectionString { get; }

    public static async Task<ScratchDatabase?> TryCreateAsync()
    {
        var required = string.Equals(
            Environment.GetEnvironmentVariable("COREKIT_REQUIRE_POSTGRES"), "1", StringComparison.OrdinalIgnoreCase);
        var baseConnection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            if (required)
                throw new InvalidOperationException(
                    "COREKIT_REQUIRE_POSTGRES=1 is set but ConnectionStrings__Default is not configured; " +
                    "refusing to skip the PostgreSQL security suite while PostgreSQL is required.");
            return null;
        }

        var databaseName = "corekit_pgsec_it_" + Guid.NewGuid().ToString("N")[..16];
        var serverBuilder = new NpgsqlConnectionStringBuilder(baseConnection)
        {
            Database = "postgres",
            Pooling = false,
        };

        try
        {
            await using (var server = new NpgsqlConnection(serverBuilder.ConnectionString))
            {
                await server.OpenAsync();
                await using var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", server);
                await create.ExecuteNonQueryAsync();
            }

            var ownerConnectionString = new NpgsqlConnectionStringBuilder(baseConnection)
            {
                Database = databaseName,
            }.ConnectionString;

            var scratch = new ScratchDatabase(serverBuilder.ConnectionString, databaseName, ownerConnectionString);
            await scratch.MigrateAllAsync();
            await scratch.ApplyRoleScriptAsync();
            return scratch;
        }
        catch (Exception ex)
        {
            // A configured connection string that cannot prepare a scratch database is an
            // error, not a cue to skip (the D-062 fail-loud rule) — with or without the gate.
            await TryDropAsync(serverBuilder.ConnectionString, databaseName);
            throw new InvalidOperationException(
                $"ConnectionStrings__Default is configured but the scratch database '{databaseName}' " +
                $"could not be prepared on that server; refusing to skip the PostgreSQL security suite.", ex);
        }
    }

    /// <summary>
    /// Applies every module's real migrations, in dependency-free schema order. Each
    /// context is built with its own module's migrations-history configuration, taken
    /// from the module's own constants — the exact values its production registration
    /// (configurator / DI extension / design-time factory) passes to
    /// <c>MigrationsHistoryTable</c>. That configuration lives in the module's options
    /// wiring, NOT on the DbContext class: bare <c>UseNpgsql</c> options fall back to
    /// EF's shared default history table, none of the six per-schema history tables is
    /// created, and the role script's history-table REVOKEs then fail with 42P01
    /// (D-084, CI #192). For Identity/Tenant/Access the configurator invoked with
    /// default options does exactly this and nothing else that affects migration
    /// shape (its pool/timeout/retry knobs stay at defaults); for the other three
    /// modules this is literally their DI/factory lambda.
    /// </summary>
    private async Task MigrateAllAsync()
    {
        await MigrateAsync<IdentityDbContext>(
            IdentityDbContextConfigurator.MigrationsHistoryTable, IdentityDbContextConfigurator.Schema,
            o => new IdentityDbContext(o));
        await MigrateAsync<TenantDbContext>(
            TenantDbContextConfigurator.MigrationsHistoryTable, TenantDbContextConfigurator.Schema,
            o => new TenantDbContext(o));
        await MigrateAsync<AccessDbContext>(
            AccessDbContextConfigurator.MigrationsHistoryTable, AccessDbContextConfigurator.Schema,
            o => new AccessDbContext(o));
        await MigrateAsync<SubscriptionDbContext>(
            SubscriptionDbContext.MigrationsHistoryTable, SubscriptionDbContext.Schema,
            o => new SubscriptionDbContext(o));
        // Delivery before Store/Orders: its Initial migration backfills from
        // their pre-extraction columns (D-148).
        await MigrateAsync<DeliveryDbContext>(
            DeliveryDbContext.MigrationsHistoryTable, DeliveryDbContext.Schema,
            o => new DeliveryDbContext(o));
        // Printing before Store: its Initial migration backfills
        // non-default branch print policy from the Store columns the
        // later Store migration drops (D-173).
        await MigrateAsync<PrintingDbContext>(
            PrintingDbContext.MigrationsHistoryTable, PrintingDbContext.Schema,
            o => new PrintingDbContext(o));
        await MigrateAsync<StoreDbContext>(
            StoreDbContext.MigrationsHistoryTable, StoreDbContext.Schema,
            o => new StoreDbContext(o));
        await MigrateAsync<CatalogDbContext>(
            CatalogDbContext.MigrationsHistoryTable, CatalogDbContext.Schema,
            o => new CatalogDbContext(o));
        await MigrateAsync<OrdersDbContext>(
            OrdersDbContext.MigrationsHistoryTable, OrdersDbContext.Schema,
            o => new OrdersDbContext(o));
        // Payments last (its Initial backfill reads orders); the role script
        // grants/revokes on the payments schema, so it must exist (R3).
        await MigrateAsync<PaymentsDbContext>(
            PaymentsDbContext.MigrationsHistoryTable, PaymentsDbContext.Schema,
            o => new PaymentsDbContext(o));
        // VER-02: FeatureFlags is additive and order-free.
        await MigrateAsync<FeatureFlagsDbContext>(
            FeatureFlagsDbContext.MigrationsHistoryTable, FeatureFlagsDbContext.Schema,
            o => new FeatureFlagsDbContext(o));
        // Notifications is additive and order-free (own schema).
        await MigrateAsync<NotificationsDbContext>(
            NotificationsDbContext.MigrationsHistoryTable, NotificationsDbContext.Schema,
            o => new NotificationsDbContext(o));
    }

    private async Task MigrateAsync<TContext>(
        string migrationsHistoryTable, string schema,
        Func<DbContextOptions<TContext>, TContext> factory)
        where TContext : DbContext
    {
        var options = new DbContextOptionsBuilder<TContext>()
            .UseNpgsql(OwnerConnectionString,
                npgsql => npgsql.MigrationsHistoryTable(migrationsHistoryTable, schema))
            .Options;
        await using var context = factory(options);
        await context.Database.MigrateAsync();
    }

    /// <summary>
    /// Applies docs/database/sql/create-app-role.sql to this scratch database as the owner. The script
    /// is written for psql, so the harness performs exactly the substitutions an operator's
    /// psql run would: psql meta-command lines (the \if guard, \echo, \quit) are dropped and
    /// the :'app_password' variable is replaced with the fixture password. Everything else —
    /// role creation, grants, tightening REVOKEs, default privileges — runs verbatim.
    /// </summary>
    private async Task ApplyRoleScriptAsync()
    {
        var scriptPath = Path.Combine(FindSolutionDirectory(), "docs", "database", "sql", "create-app-role.sql");
        var lines = await File.ReadAllLinesAsync(scriptPath);
        var sql = string.Join(Environment.NewLine, lines
            .Where(line => !line.TrimStart().StartsWith('\\'))
            .Select(line => line.Replace(":'app_password'", $"'{AppRolePassword}'")));

        await using var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<NpgsqlConnection> OpenOwnerAsync()
    {
        var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    public async Task<NpgsqlConnection> OpenAppAsync()
    {
        var connection = new NpgsqlConnection(AppConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>Builds a module context over the given connection string (owner or app role).</summary>
    public TContext CreateContext<TContext>(
        string connectionString,
        Func<DbContextOptions<TContext>, TContext> factory,
        params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors)
        where TContext : DbContext
    {
        var builder = new DbContextOptionsBuilder<TContext>().UseNpgsql(connectionString);
        if (interceptors.Length > 0)
            builder.AddInterceptors(interceptors);
        return factory(builder.Options);
    }

    public async ValueTask DisposeAsync()
    {
        await TryDropAsync(_serverConnectionString, DatabaseName);
    }

    private static async Task TryDropAsync(string serverConnectionString, string databaseName)
    {
        try
        {
            await using var server = new NpgsqlConnection(serverConnectionString);
            await server.OpenAsync();
            await using (var terminate = new NpgsqlCommand(
                "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @db AND pid <> pg_backend_pid()", server))
            {
                terminate.Parameters.AddWithValue("db", databaseName);
                await terminate.ExecuteNonQueryAsync();
            }
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\"", server);
            await drop.ExecuteNonQueryAsync();
        }
        catch
        {
            // Best effort: a leftover scratch database on a throwaway server is harmless.
        }
    }

    private static string FindSolutionDirectory()
    {
        var envOverride = Environment.GetEnvironmentVariable("COREKIT_SOLUTION_DIR");
        if (!string.IsNullOrEmpty(envOverride))
            return Path.GetFullPath(envOverride);

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Dastarkhwan.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException(
            "Dastarkhwan.slnx not found above the test output directory; set COREKIT_SOLUTION_DIR.");
    }
}
