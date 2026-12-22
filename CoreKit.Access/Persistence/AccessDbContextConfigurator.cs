using Npgsql;

namespace CoreKit.Access.Persistence;

/// <summary>
/// The single place that decides how Access connects to PostgreSQL. The running app and the
/// 'dotnet ef' tool both use it, so they cannot disagree.
/// </summary>
public static class AccessDbContextConfigurator
{
    /// <summary>Access keeps its own migration history in the access schema, so it never mixes with another module's.</summary>
    public const string MigrationsHistoryTable = "__AccessMigrationsHistory";
    public const string Schema = "access";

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