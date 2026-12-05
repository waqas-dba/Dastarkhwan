using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CoreKit.Subscription.Tests.Support;

/// <summary>
/// Provider selection for this suite's service-test harness (QA-4, D-062). Mirrors the
/// Access/Identity convention exactly: when <c>ConnectionStrings__Default</c> is present in the
/// environment, contexts are built with Npgsql against an isolated scratch database created on
/// that server (database-per-test-instance, dropped on disposal — the Access
/// <c>PostgresScratchDb</c> pattern); otherwise contexts use the in-memory SQLite connection
/// each test class already owns, exactly as before. Access's helper is asynchronous; this one
/// is synchronous because every harness in this suite constructs its context in a constructor.
///
/// Fail-loud rule (the QA-4 defect was the silent mode): when
/// <c>COREKIT_REQUIRE_POSTGRES=1</c> is set but no connection string is configured, or a
/// configured server cannot create the scratch database, construction throws — the suite can
/// never silently fall back to SQLite while CI believes PostgreSQL ran. A configured-but-
/// unreachable server throws even without the gate variable: an explicitly configured
/// connection that does not work is an error, not a cue to change providers.
/// </summary>
internal sealed class TestDb : IDisposable
{
    private readonly string? _serverConnectionString;
    private readonly string? _databaseName;
    private readonly string? _postgresConnectionString;

    private TestDb(string? serverConnectionString, string? databaseName, string? postgresConnectionString)
    {
        _serverConnectionString = serverConnectionString;
        _databaseName = databaseName;
        _postgresConnectionString = postgresConnectionString;
    }

    public bool IsPostgres => _postgresConnectionString is not null;

    public static TestDb Create()
    {
        var required = string.Equals(
            Environment.GetEnvironmentVariable("COREKIT_REQUIRE_POSTGRES"), "1", StringComparison.OrdinalIgnoreCase);
        var baseConnection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            if (required)
                throw new InvalidOperationException(
                    "COREKIT_REQUIRE_POSTGRES=1 is set but ConnectionStrings__Default is not configured; " +
                    "refusing to run the Subscription suite on SQLite while PostgreSQL is required (QA-4).");
            return new TestDb(null, null, null);
        }

        var databaseName = "corekit_subscription_it_" + Guid.NewGuid().ToString("N")[..16];
        try
        {
            var serverBuilder = new NpgsqlConnectionStringBuilder(baseConnection)
            {
                Database = "postgres",
                Pooling = false
            };

            using var connection = new NpgsqlConnection(serverBuilder.ConnectionString);
            connection.Open();

            using (var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection))
                create.ExecuteNonQuery();

            return new TestDb(
                serverBuilder.ConnectionString,
                databaseName,
                new NpgsqlConnectionStringBuilder(baseConnection) { Database = databaseName }.ConnectionString);
        }
        catch (Exception ex)
        {
            TryDrop(ServerConnectionString(baseConnection), databaseName);
            throw new InvalidOperationException(
                $"ConnectionStrings__Default is configured but an isolated PostgreSQL scratch database " +
                $"could not be created on that server; refusing to fall back to SQLite (QA-4). " +
                $"COREKIT_REQUIRE_POSTGRES={(required ? "1" : "unset")}.", ex);
        }

        static string ServerConnectionString(string conn) => new NpgsqlConnectionStringBuilder(conn)
        {
            Database = "postgres",
            Pooling = false
        }.ConnectionString;
    }

    /// <summary>Starts an options builder for <typeparamref name="TContext"/> on the selected
    /// provider: Npgsql against this instance's scratch database when PostgreSQL is configured,
    /// otherwise the test class's in-memory SQLite connection. Callers may keep chaining
    /// (e.g. <c>.AddInterceptors(...)</c>) exactly as they did on the SQLite builder.</summary>
    public DbContextOptionsBuilder<TContext> Builder<TContext>(SqliteConnection sqliteConnection)
        where TContext : DbContext
        => IsPostgres
            ? new DbContextOptionsBuilder<TContext>().UseNpgsql(_postgresConnectionString)
            : new DbContextOptionsBuilder<TContext>().UseSqlite(sqliteConnection);

    public void Dispose()
    {
        if (_serverConnectionString is not null && _databaseName is not null)
            TryDrop(_serverConnectionString, _databaseName);
    }

    private static void TryDrop(string serverConnectionString, string databaseName)
    {
        try
        {
            using var connection = new NpgsqlConnection(serverConnectionString);
            connection.Open();

            using (var terminate = new NpgsqlCommand(
                "SELECT pg_terminate_backend(pid) FROM pg_stat_activity " +
                $"WHERE datname = '{databaseName}' AND pid <> pg_backend_pid()", connection))
                terminate.ExecuteNonQuery();

            using (var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\"", connection))
                drop.ExecuteNonQuery();
        }
        catch
        {
            // Best effort: a leaked uniquely named scratch database is harmless.
        }
    }
}
