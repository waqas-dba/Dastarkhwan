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
    /// Null keeps the connection-string value, capped by policy;
    /// 0 or above the policy ceiling is refused at startup.</summary>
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
    /// <summary>Hard ceiling for the shared pool, whichever source set
    /// it (Database:MaxPoolSize or the connection string). The shipped
    /// budget is 50 of PostgreSQL max_connections=100, raised together
    /// (docker-compose.yml); 200 allows that pair to double twice on a
    /// bigger host while still refusing a typo such as 500, which would
    /// turn pool exhaustion into server-side "too many clients" for
    /// backup/monitoring/admin too (DB lifecycle audit A-3).</summary>
    public const int MaxPoolSizeCeiling = 200;

    /// <summary>Hard ceiling for one command, whichever source set it
    /// (Database:CommandTimeoutSeconds or the connection string).
    /// Default is 30 s; 300 s leaves room for the heaviest legitimate
    /// single statement while refusing values that effectively remove
    /// the bound (DB lifecycle audit C-2).</summary>
    public const int CommandTimeoutSecondsCeiling = 300;

    public static (int MaxPoolSize, int? CommandTimeoutSeconds, bool Retry, int RetryAttempts)
        Resolve(DatabaseOptions options, int existingPoolSize)
    {
        if (options.MaxPoolSize is <= 0 or > MaxPoolSizeCeiling)
            throw new InvalidOperationException(
                $"Database:MaxPoolSize must be between 1 and {MaxPoolSizeCeiling} when set.");
        if (options.CommandTimeoutSeconds is <= 0 or > CommandTimeoutSecondsCeiling)
            throw new InvalidOperationException(
                $"Database:CommandTimeoutSeconds must be between 1 and {CommandTimeoutSecondsCeiling} when set.");
        if (options.MaxRetryAttempts < 1)
            throw new InvalidOperationException("Database:MaxRetryAttempts must be at least 1.");
        // Unconditional, like ValidateConnectionStringParameters: an
        // out-of-bounds pool in the string is refused even when
        // Database:MaxPoolSize would overwrite it, so the operator
        // removes the misconfiguration instead of relying on override
        // order. (The driver default 100 is within bounds and is
        // capped to 50 below when no config value is set.)
        if (existingPoolSize is <= 0 or > MaxPoolSizeCeiling)
            throw new InvalidOperationException(
                $"Connection string Maximum Pool Size must be between 1 and {MaxPoolSizeCeiling}; " +
                "the shared pool is capped so backup/monitoring/admin keep headroom.");
        var pool = options.MaxPoolSize
            ?? (existingPoolSize == 100 ? 50 : existingPoolSize);
        return (pool, options.CommandTimeoutSeconds,
            options.EnableRetryOnFailure, options.MaxRetryAttempts);
    }

    /// <summary>
    /// Refuses connection-string parameters that would silently defeat
    /// the shared bounded pool or remove every timeout bound (DB
    /// lifecycle audit A-2/C-2). Every DbContext registration passes
    /// the parsed NpgsqlConnectionStringBuilder values here before
    /// applying <see cref="Resolve"/>; parsing stays with Npgsql in the
    /// callers so this kernel needs no package reference, and keyword
    /// spacing/case variants are already canonicalised by the builder
    /// (unknown keywords are refused by the builder itself). Refusal
    /// is unconditional — even where
    /// Database:CommandTimeoutSeconds would overwrite Command Timeout —
    /// because an explicit unlimited value in the string is operator
    /// misconfiguration that must be removed, not silently overridden.
    /// </summary>
    public static void ValidateConnectionStringParameters(
        bool pooling, bool multiplexing, int timeoutSeconds, int commandTimeoutSeconds)
    {
        if (!pooling)
            throw new InvalidOperationException(
                "Connection string Pooling=false is refused: all DbContexts share one bounded " +
                "Npgsql pool (FA-DB-08); remove Pooling=false from ConnectionStrings:Default.");
        if (multiplexing)
            throw new InvalidOperationException(
                "Connection string Multiplexing=true is refused: multiplexing is incompatible " +
                "with the RLS session-GUC model; remove it from ConnectionStrings:Default.");
        if (timeoutSeconds <= 0)
            throw new InvalidOperationException(
                "Connection string Timeout must be positive: Timeout=0 means unlimited " +
                "connect/pool-acquisition wait; remove it or set a bounded value.");
        if (commandTimeoutSeconds is <= 0 or > CommandTimeoutSecondsCeiling)
            throw new InvalidOperationException(
                $"Connection string Command Timeout must be between 1 and {CommandTimeoutSecondsCeiling}: " +
                "Command Timeout=0 means unlimited; remove it or set a bounded value " +
                "(Database:CommandTimeoutSeconds governs when set).");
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
