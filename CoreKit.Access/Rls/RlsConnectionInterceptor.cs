using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CoreKit.Access.Rls;

public sealed class RlsConnectionInterceptor : DbConnectionInterceptor
{
    private readonly RlsContext _context;
    public RlsConnectionInterceptor(RlsContext context) => _context = context;

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await ApplyAsync(connection, _context.Current, cancellationToken);
    }

    private static async Task ApplyAsync(
        DbConnection connection, RlsState state, CancellationToken ct)
    {
        if (connection.GetType().FullName != "Npgsql.NpgsqlConnection") return;

        var userId = state.UserId?.ToString("D") ?? string.Empty;
        var tenantId = state.TenantId?.ToString("D") ?? string.Empty;
        var isAdmin = state.IsPlatformAdmin ? "true" : "false";
        var isSystem = state.IsSystem ? "true" : "false";

        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT set_config('app.current_user_id', @u, false), " +
            "       set_config('app.current_tenant_id', @t, false), " +
            "       set_config('app.is_platform_admin', @a, false), " +
            "       set_config('app.is_system', @s, false)";
        AddParam(cmd, "u", userId);
        AddParam(cmd, "t", tenantId);
        AddParam(cmd, "a", isAdmin);
        AddParam(cmd, "s", isSystem);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void AddParam(DbCommand cmd, string name, string value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
