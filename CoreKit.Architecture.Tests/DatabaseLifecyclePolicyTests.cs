using System;
using System.IO;
using CoreKit.Shared;
using Xunit;

namespace CoreKit.Architecture.Tests;

/// <summary>
/// DB connection-lifecycle audit fixes (lane D): the shared pool policy
/// refuses connection-string parameters that defeat the bounded pool
/// or remove timeout bounds (A-2/C-2), ceilings are enforced (A-3),
/// retry config is forwarded by compose (A-4), the startup RLS probe
/// does not dispose the EF-owned connection (B-01), and RLS reset is
/// bounded like sync (B-02). Behaviour tests cover the policy itself;
/// source pins cover all 12 registration paths (see
/// DatabasePoolingPinTests) and the B-01/B-02 shapes. The configurators
/// are not executed here: this project has no ASP.NET Core framework
/// reference, so loading EF options types would fail at runtime.
/// </summary>
public sealed class DatabaseLifecyclePolicyTests
{
    private static string Read(string relative)
    {
        var path = Path.Combine(SolutionInventory.SolutionDir,
            relative.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"Expected production file is missing: {path}");
        return File.ReadAllText(path);
    }

    // ---- ValidateConnectionStringParameters (A-2/C-2) ----

    [Fact]
    public void Driver_defaults_are_accepted()
        => DatabasePoolPolicy.ValidateConnectionStringParameters(
            pooling: true, multiplexing: false, timeoutSeconds: 15, commandTimeoutSeconds: 30);

    [Theory]
    [InlineData(false, false, 15, 30)]   // Pooling=false
    [InlineData(true, true, 15, 30)]    // Multiplexing=true
    [InlineData(true, false, 0, 30)]    // Timeout=0 (unlimited)
    [InlineData(true, false, -1, 30)]
    [InlineData(true, false, 15, 0)]    // Command Timeout=0 (unlimited)
    [InlineData(true, false, 15, -1)]
    [InlineData(true, false, 15, 301)]  // above command-timeout ceiling
    public void Dangerous_connection_string_parameters_are_refused(
        bool pooling, bool multiplexing, int timeout, int commandTimeout)
        => Assert.Throws<InvalidOperationException>(() =>
            DatabasePoolPolicy.ValidateConnectionStringParameters(
                pooling, multiplexing, timeout, commandTimeout));

    [Fact]
    public void Command_timeout_at_ceiling_is_accepted()
        => DatabasePoolPolicy.ValidateConnectionStringParameters(
            pooling: true, multiplexing: false, timeoutSeconds: 15,
            commandTimeoutSeconds: DatabasePoolPolicy.CommandTimeoutSecondsCeiling);

    // ---- Resolve ceilings (A-3/C-2) ----

    [Fact]
    public void Resolve_still_caps_driver_default_pool_to_50()
    {
        var (pool, _, _, _) = DatabasePoolPolicy.Resolve(new DatabaseOptions(), existingPoolSize: 100);
        Assert.Equal(50, pool);
    }

    [Fact]
    public void Resolve_keeps_explicit_non_default_connection_string_pool()
    {
        var (pool, _, _, _) = DatabasePoolPolicy.Resolve(new DatabaseOptions(), existingPoolSize: 20);
        Assert.Equal(20, pool);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(201)]
    [InlineData(500)]
    public void Resolve_refuses_config_pool_outside_bounds(int maxPoolSize)
        => Assert.Throws<InvalidOperationException>(() =>
            DatabasePoolPolicy.Resolve(
                new DatabaseOptions { MaxPoolSize = maxPoolSize }, existingPoolSize: 100));

    [Fact]
    public void Resolve_accepts_pool_at_ceiling()
    {
        var (pool, _, _, _) = DatabasePoolPolicy.Resolve(
            new DatabaseOptions { MaxPoolSize = DatabasePoolPolicy.MaxPoolSizeCeiling },
            existingPoolSize: 100);
        Assert.Equal(DatabasePoolPolicy.MaxPoolSizeCeiling, pool);
    }

    [Theory]
    [InlineData(201)]
    [InlineData(500)]
    public void Resolve_refuses_connection_string_pool_above_ceiling(int existingPoolSize)
        => Assert.Throws<InvalidOperationException>(() =>
            DatabasePoolPolicy.Resolve(new DatabaseOptions(), existingPoolSize));

    [Fact]
    public void Resolve_refuses_string_pool_above_ceiling_even_when_config_overrides()
        => Assert.Throws<InvalidOperationException>(() =>
            DatabasePoolPolicy.Resolve(
                new DatabaseOptions { MaxPoolSize = 50 }, existingPoolSize: 500));

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    [InlineData(301)]
    [InlineData(86400)]
    public void Resolve_refuses_command_timeout_outside_bounds(int seconds)
        => Assert.Throws<InvalidOperationException>(() =>
            DatabasePoolPolicy.Resolve(
                new DatabaseOptions { CommandTimeoutSeconds = seconds }, existingPoolSize: 100));

    [Fact]
    public void Resolve_accepts_command_timeout_at_ceiling()
    {
        var (_, timeout, _, _) = DatabasePoolPolicy.Resolve(
            new DatabaseOptions
            {
                CommandTimeoutSeconds = DatabasePoolPolicy.CommandTimeoutSecondsCeiling,
            },
            existingPoolSize: 100);
        Assert.Equal(DatabasePoolPolicy.CommandTimeoutSecondsCeiling, timeout);
    }

    // ---- A-4: retry config forwarded by compose/env/registry ----

    [Fact]
    public void Retry_config_is_forwarded_by_compose_env_and_registry()
    {
        var compose = Read("docker-compose.yml");
        Assert.Contains("Database__EnableRetryOnFailure: ${DATABASE_ENABLE_RETRY_ON_FAILURE:-false}",
            compose, StringComparison.Ordinal);
        Assert.Contains("Database__MaxRetryAttempts: ${DATABASE_MAX_RETRY_ATTEMPTS:-6}",
            compose, StringComparison.Ordinal);

        var env = Read("docker-compose.env.example");
        Assert.Contains("DATABASE_ENABLE_RETRY_ON_FAILURE=false", env, StringComparison.Ordinal);
        Assert.Contains("DATABASE_MAX_RETRY_ATTEMPTS=6", env, StringComparison.Ordinal);

        var registry = Read("Dastarkhwan.Web/Configuration/ConfigRegistry.cs");
        Assert.Contains("\"DATABASE_ENABLE_RETRY_ON_FAILURE\", \"Database__EnableRetryOnFailure\"",
            registry, StringComparison.Ordinal);
        Assert.Contains("\"DATABASE_MAX_RETRY_ATTEMPTS\", \"Database__MaxRetryAttempts\"",
            registry, StringComparison.Ordinal);
    }

    // ---- B-01: startup probe must not dispose the EF-owned connection ----

    [Fact]
    public void Startup_probe_opens_and_closes_through_ef_not_dispose()
    {
        var text = Read("Dastarkhwan.Web/Composition/StartupComposition.cs");
        Assert.DoesNotContain("await using var conn = accessDb.Database.GetDbConnection()",
            text, StringComparison.Ordinal);
        Assert.Contains("await accessDb.Database.OpenConnectionAsync()",
            text, StringComparison.Ordinal);
        Assert.Contains("await db.Database.CloseConnectionAsync()",
            text, StringComparison.Ordinal);
        // Commands/readers remain ours to dispose.
        Assert.Contains("await using var cmd = conn.CreateCommand()",
            text, StringComparison.Ordinal);
    }

    // ---- B-02: RLS reset bounded like sync; sync paths carry a command timeout ----

    [Fact]
    public void Rls_reset_is_bounded_and_commands_carry_a_timeout()
    {
        var text = Read("CoreKit.Access/Rls/RlsSession.cs");
        // ResetAsync uses the same bounded executor as SyncAsync.
        Assert.Contains(
            "await ExecuteBoundedAsync(token => cmd.ExecuteNonQueryAsync(token), SyncTimeout);",
            text, StringComparison.Ordinal);
        Assert.DoesNotContain("await cmd.ExecuteNonQueryAsync(ct);",
            text, StringComparison.Ordinal);
        // Build stamps the driver-level timeout the sync paths rely on.
        Assert.Contains("cmd.CommandTimeout = (int)SyncTimeout.TotalSeconds;",
            text, StringComparison.Ordinal);
    }
}
