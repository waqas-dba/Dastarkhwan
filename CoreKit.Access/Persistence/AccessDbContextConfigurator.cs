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
        AccessDatabaseOptions? database = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);

        // FA-DB-08: explicit Database:MaxPoolSize wins; an explicit
        // non-default pool size in the connection string is kept;
        // otherwise cap at 50 (half of PostgreSQL's default
        // max_connections=100, reserving the rest for backup,
        // monitoring and admin). Every one of the nine contexts applies
        // the SAME rule to the SAME connection string, so Npgsql keeps
        // ONE shared pool bounded by this cap — not nine pools.
        if (database?.MaxPoolSize is > 0)
            builder.MaxPoolSize = database.MaxPoolSize.Value;
        else if (builder.MaxPoolSize == 100)
            builder.MaxPoolSize = 50;

        if (database?.CommandTimeoutSeconds is > 0)
            builder.CommandTimeout = database.CommandTimeoutSeconds.Value;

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