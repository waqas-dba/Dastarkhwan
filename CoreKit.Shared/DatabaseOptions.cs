namespace CoreKit.Shared;

/// <summary>
/// The ONE owner of the shared "Database" configuration section
/// (centralized configuration program): previously three option types
/// (Identity/Tenant/Access) plus nine hand-copied ApplyDatabaseOptions
/// decision blocks. All twelve DbContexts transform the same
/// ConnectionStrings:Default through <see cref="DatabasePoolPolicy"/>
/// so Npgsql keeps one shared bounded pool. Pure kernel: no package
/// or framework references, like the rest of CoreKit.Shared.
/// </summary>
public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    /// <summary>Maximum pooled connections (Npgsql default 100).
    /// Null/0 keeps the connection-string value, capped by policy.</summary>
    public int? MaxPoolSize { get; set; }

    /// <summary>Command timeout seconds (Npgsql default 30).</summary>
    public int? CommandTimeoutSeconds { get; set; }

    /// <summary>Retry transient Npgsql failures (EF default off).</summary>
    public bool EnableRetryOnFailure { get; set; }

    /// <summary>Retry attempts when enabled (EF default 6).</summary>
    public int MaxRetryAttempts { get; set; } = 6;
}

/// <summary>The single pool/timeout/retry decision every context
/// applies identically (FA-DB-08): explicit config wins, an explicit
/// non-default connection-string pool is kept, otherwise cap 50 —
/// half of PostgreSQL's default max_connections, reserving the rest
/// for backup/monitoring/admin.</summary>
public static class DatabasePoolPolicy
{
    public static (int MaxPoolSize, int? CommandTimeoutSeconds, bool Retry, int RetryAttempts)
        Resolve(DatabaseOptions options, int existingPoolSize)
    {
        if (options.MaxPoolSize is <= 0)
            throw new InvalidOperationException("Database:MaxPoolSize must be positive when set.");
        if (options.CommandTimeoutSeconds is <= 0)
            throw new InvalidOperationException("Database:CommandTimeoutSeconds must be positive when set.");
        if (options.MaxRetryAttempts < 1)
            throw new InvalidOperationException("Database:MaxRetryAttempts must be at least 1.");
        var pool = options.MaxPoolSize
            ?? (existingPoolSize == 100 ? 50 : existingPoolSize);
        return (pool, options.CommandTimeoutSeconds,
            options.EnableRetryOnFailure, options.MaxRetryAttempts);
    }

    /// <summary>Reads the section values without a binder dependency
    /// (callers pass raw configuration values).</summary>
    public static DatabaseOptions FromValues(
        int? maxPoolSize, int? commandTimeoutSeconds,
        bool enableRetryOnFailure, int? maxRetryAttempts) => new()
    {
        MaxPoolSize = maxPoolSize,
        CommandTimeoutSeconds = commandTimeoutSeconds,
        EnableRetryOnFailure = enableRetryOnFailure,
        MaxRetryAttempts = maxRetryAttempts ?? 6,
    };
}
