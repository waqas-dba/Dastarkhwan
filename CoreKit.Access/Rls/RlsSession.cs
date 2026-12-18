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

        /// <summary>True when the applied sync was transaction-local (E-8, plan §2.2):
        /// those values die with the transaction, so they must never justify skipping
        /// a later session-level sync.</summary>
        public bool Local;
    }

    private static readonly ConditionalWeakTable<DbConnection, Applied> Table = new();

    /// <summary>
    /// The sync statement for one locality (E-8 resolution, RLS plan §2.2): with a
    /// transaction attached the GUCs are transaction-local (<c>true</c>) so they live
    /// and die with the transaction and a rollback removes them by construction;
    /// on a bare connection they are session-level (<c>false</c>).
    /// </summary>
    internal static string SqlFor(bool transactionLocal)
    {
        var local = transactionLocal ? "true" : "false";
        return
            $"SELECT set_config('app.current_user_id', @u, {local}), " +
            $"       set_config('app.current_tenant_id', @t, {local}), " +
            $"       set_config('app.is_platform_admin', @a, {local}), " +
            $"       set_config('app.is_system', @s, {local}), " +
            $"       set_config('app.platform_scope', @p, {local})";
    }

    /// <summary>
    /// Whether an already-applied sync makes a new sync unnecessary. A prior
    /// transaction-local sync never justifies skipping a session-level sync (the
    /// local values died with their transaction); every other same-state repeat
    /// may be skipped. The transaction interceptor also invalidates on every
    /// transaction end — this rule is the belt-and-braces half (plan §2.2 point 3).
    /// </summary>
    internal static bool ShouldSkip(bool has, RlsState applied, bool appliedLocal, RlsState desired, bool nowLocal)
        => has && applied.Equals(desired) && !(appliedLocal && !nowLocal);

    public static bool IsNpgsql(DbConnection c) => c.GetType().FullName == "Npgsql.NpgsqlConnection";

    public static void Invalidate(DbConnection? c)
    {
        if (c is not null && Table.TryGetValue(c, out var a)) a.Has = false;
    }

    public static async Task SyncAsync(DbConnection? c, RlsState desired, CancellationToken ct, DbTransaction? transaction = null)
    {
        if (c is null || !IsNpgsql(c) || c.State != ConnectionState.Open) return;
        var applied = Table.GetOrCreateValue(c);
        if (ShouldSkip(applied.Has, applied.State, applied.Local, desired, transaction is not null)) return;
        await using var cmd = Build(c, desired, transaction);
        await cmd.ExecuteNonQueryAsync(ct);
        applied.State = desired;
        applied.Has = true;
        applied.Local = transaction is not null;
    }

    public static void Sync(DbConnection? c, RlsState desired, DbTransaction? transaction = null)
    {
        if (c is null || !IsNpgsql(c) || c.State != ConnectionState.Open) return;
        var applied = Table.GetOrCreateValue(c);
        if (ShouldSkip(applied.Has, applied.State, applied.Local, desired, transaction is not null)) return;
        using var cmd = Build(c, desired, transaction);
        cmd.ExecuteNonQuery();
        applied.State = desired;
        applied.Has = true;
        applied.Local = transaction is not null;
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
        cmd.CommandText = SqlFor(transaction is not null);
        Add(cmd, "u", state.UserId?.ToString("D") ?? string.Empty);
        Add(cmd, "t", state.TenantId?.ToString("D") ?? string.Empty);
        Add(cmd, "a", state.IsPlatformAdmin ? "true" : "false");
        Add(cmd, "s", state.IsSystem ? "true" : "false");
        Add(cmd, "p", state.IsPlatformScope ? "true" : "false");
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
