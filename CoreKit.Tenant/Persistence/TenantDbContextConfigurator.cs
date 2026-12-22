using Npgsql;

namespace CoreKit.Tenant.Persistence;

/// <summary>
/// The single place that decides how Tenant connects to PostgreSQL. The running app and the
/// 'dotnet ef' tool both use it, so they cannot disagree.
/// </summary>
public static class TenantDbContextConfigurator
{
    /// <summary>Tenant keeps its own migration history in the tenant schema, so it never mixes with Identity's or another module's.</summary>
    public const string MigrationsHistoryTable = "__TenantMigrationsHistory";
    public const string Schema = "tenant";

    public static DbContextOptionsBuilder Configure(
        DbContextOptionsBuilder options,
        string connectionString,
        CoreKit.Shared.DatabaseOptions? database = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        // Refuse Pooling=false / Multiplexing=true / unlimited timeouts
        // smuggled in the connection string (DB lifecycle audit A-2/C-2).
        CoreKit.Shared.DatabasePoolPolicy.ValidateConnectionStringParameters(
            builder.Pooling, builder.Multiplexing, builder.Timeout, builder.CommandTimeout);

        // FA-DB-08 single-owner decision (CoreKit.Shared).
        var (pool, timeout, _, _) = CoreKit.Shared.DatabasePoolPolicy.Resolve(
            database ?? new CoreKit.Shared.DatabaseOptions(), builder.MaxPoolSize);
        builder.MaxPoolSize = pool;
        if (timeout is > 0)
            builder.CommandTimeout = timeout.Value;

        options.UseNpgsql(
            builder.ConnectionString,
            npgsql =>
            {
                npgsql.MigrationsHistoryTable(MigrationsHistoryTable, Schema);

                if (database?.EnableRetryOnFailure == true)
                {
                    npgsql.EnableRetryOnFailure(
                        maxRetryCount: database.MaxRetryAttempts,
                        maxRetryDelay: TimeSpan.FromSeconds(5),
                        errorCodesToAdd: null);
                }
            });

        return options;
    }
}