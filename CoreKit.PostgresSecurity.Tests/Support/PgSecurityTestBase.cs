namespace CoreKit.PostgresSecurity.Tests.Support;

/// <summary>
/// One scratch database per test class (created, migrated with the real migrations, given
/// the runtime role, seeded with the two-tenant fixture). When PostgreSQL is not
/// configured, <see cref="Db"/> is null and every scenario fails explicitly via
/// <see cref="RequireAvailable"/> (NOT EXECUTED) — never a silent pass. In CI the
/// COREKIT_REQUIRE_POSTGRES gate makes unavailability fail even earlier, at creation.
/// Test parallelization is disabled for this assembly: the runtime role is cluster-level
/// state shared by every scratch database on the server.
/// </summary>
public abstract class PgSecurityTestBase : IAsyncLifetime
{
    protected ScratchDatabase? Db { get; private set; }

    protected bool Available => Db is not null;

    /// <summary>
    /// First line of every scenario: proceeds only when the scratch
    /// database exists; otherwise throws the explicit NOT EXECUTED
    /// failure (see <see cref="PostgresGate"/>). Replaces the former
    /// <c>if (!Available) return;</c> silent pass.
    /// </summary>
    protected void RequireAvailable()
    {
        if (Db is null)
            throw PostgresGate.NotExecuted();
    }

    public async Task InitializeAsync()
    {
        Db = await ScratchDatabase.TryCreateAsync();
        if (Db is not null)
            await SeedData.SeedAsync(Db);
    }

    public async Task DisposeAsync()
    {
        if (Db is not null)
            await Db.DisposeAsync();
    }

    /// <summary>
    /// Runs <paramref name="body"/> as the runtime role inside one transaction with the
    /// given session context applied transaction-locally (the exact shape the policies
    /// read: set_config(..., true)). No tenant/platform/system arguments = the
    /// fail-closed case (the user-id GUC is still set, mirroring RlsSession's four-GUC
    /// shape; no policy consumes it). The transaction is NEVER committed: disposal
    /// rolls it back, which keeps every fact hermetic. Facts that must observe their
    /// own write from a later call use <see cref="AsAppCommittedAsync{T}"/> instead.
    /// </summary>
    protected async Task<T> AsAppAsync<T>(
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> body,
        Guid? tenant = null, bool platform = false, bool system = false)
    {
        await using var connection = await Db!.OpenAppAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        if (tenant is { } tenantId)
            await SetConfigAsync(connection, transaction, "app.current_tenant_id", tenantId.ToString());
        if (platform)
            await SetConfigAsync(connection, transaction, "app.is_platform_admin", "true");
        if (system)
            await SetConfigAsync(connection, transaction, "app.is_system", "true");
        await SetConfigAsync(connection, transaction, "app.current_user_id", SeedData.UserA.ToString());
        return await body(connection, transaction);
    }

    /// <summary>
    /// <see cref="AsAppAsync{T}"/> with a commit before the connection closes, for the
    /// few facts whose assertion is that a write persists into a separate session.
    /// </summary>
    protected async Task<T> AsAppCommittedAsync<T>(
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> body,
        Guid? tenant = null, bool platform = false, bool system = false)
    {
        await using var connection = await Db!.OpenAppAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        if (tenant is { } tenantId)
            await SetConfigAsync(connection, transaction, "app.current_tenant_id", tenantId.ToString());
        if (platform)
            await SetConfigAsync(connection, transaction, "app.is_platform_admin", "true");
        if (system)
            await SetConfigAsync(connection, transaction, "app.is_system", "true");
        await SetConfigAsync(connection, transaction, "app.current_user_id", SeedData.UserA.ToString());
        var result = await body(connection, transaction);
        await transaction.CommitAsync();
        return result;
    }

    protected Task AsAppAsync(
        Func<NpgsqlConnection, NpgsqlTransaction, Task> body,
        Guid? tenant = null, bool platform = false, bool system = false)
        => AsAppAsync(async (c, t) => { await body(c, t); return 0; }, tenant, platform, system);

    private static async Task SetConfigAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string name, string value)
    {
        await using var command = new NpgsqlCommand("SELECT set_config(@name, @value, true)", connection, transaction);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("value", value);
        await command.ExecuteNonQueryAsync();
    }

    protected static async Task<long> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    protected static async Task<int> ExecAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return await command.ExecuteNonQueryAsync();
    }

    protected static async Task<List<Guid>> GuidsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<Guid>();
        while (await reader.ReadAsync())
            result.Add(reader.GetGuid(0));
        return result;
    }
}
