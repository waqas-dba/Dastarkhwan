using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;

namespace CoreKit.Access.Rls;

/// <summary>
/// Keeps the PostgreSQL session variables used by RLS policies in sync with <see cref="RlsContext"/>.
/// Tracks what was last applied per physical connection object so a scope change on an already-open
/// connection (or a rolled-back transaction that reverted the GUCs) is re-applied before the next command.
/// </summary>
internal static class RlsSession
{
    private sealed class Applied
    {
        public RlsState State;
        public bool Has;
    }

    private static readonly ConditionalWeakTable<DbConnection, Applied> Table = new();

    private const string Sql =
        "SELECT set_config('app.current_user_id', @u, false), " +
        "       set_config('app.current_tenant_id', @t, false), " +
        "       set_config('app.is_platform_admin', @a, false), " +
        "       set_config('app.is_system', @s, false)";

    public static bool IsNpgsql(DbConnection c) => c.GetType().FullName == "Npgsql.NpgsqlConnection";

    public static void Invalidate(DbConnection? c)
    {
        if (c is not null && Table.TryGetValue(c, out var a)) a.Has = false;
    }

    public static async Task SyncAsync(DbConnection? c, RlsState desired, CancellationToken ct, DbTransaction? transaction = null)
    {
        if (c is null || !IsNpgsql(c) || c.State != ConnectionState.Open) return;
        var applied = Table.GetOrCreateValue(c);
        if (applied.Has && applied.State.Equals(desired)) return;
        await using var cmd = Build(c, desired, transaction);
        await cmd.ExecuteNonQueryAsync(ct);
        applied.State = desired;
        applied.Has = true;
    }

    public static void Sync(DbConnection? c, RlsState desired, DbTransaction? transaction = null)
    {
        if (c is null || !IsNpgsql(c) || c.State != ConnectionState.Open) return;
        var applied = Table.GetOrCreateValue(c);
        if (applied.Has && applied.State.Equals(desired)) return;
        using var cmd = Build(c, desired, transaction);
        cmd.ExecuteNonQuery();
        applied.State = desired;
        applied.Has = true;
    }

    /// <summary>Clears the variables before the connection returns to the pool (matters behind PgBouncer).</summary>
    public static async Task ResetAsync(DbConnection c, CancellationToken ct)
    {
        if (!IsNpgsql(c) || c.State != ConnectionState.Open) return;
        try
        {
            await using var cmd = Build(c, RlsState.Empty);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch
        {
            // Connection may be broken or in an aborted transaction; the pool resets it anyway.
        }
        finally
        {
            Invalidate(c);
        }
    }

    public static void Reset(DbConnection c)
    {
        if (!IsNpgsql(c) || c.State != ConnectionState.Open) return;
        try
        {
            using var cmd = Build(c, RlsState.Empty);
            cmd.ExecuteNonQuery();
        }
        catch
        {
        }
        finally
        {
            Invalidate(c);
        }
    }

    private static DbCommand Build(DbConnection c, RlsState state, DbTransaction? transaction = null)
    {
        var cmd = c.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = Sql;
        Add(cmd, "u", state.UserId?.ToString("D") ?? string.Empty);
        Add(cmd, "t", state.TenantId?.ToString("D") ?? string.Empty);
        Add(cmd, "a", state.IsPlatformAdmin ? "true" : "false");
        Add(cmd, "s", state.IsSystem ? "true" : "false");
        return cmd;
    }

    private static void Add(DbCommand cmd, string name, string value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
