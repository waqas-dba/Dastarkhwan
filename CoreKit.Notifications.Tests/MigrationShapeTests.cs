using System.Reflection;
using CoreKit.Notifications.Persistence.Migrations;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace CoreKit.Notifications.Tests;

/// <summary>RLS shape of the first migration (Lane D F-04): policies
/// are hand-written SQL in the migration, so pin their presence and
/// legs here. Real PostgreSQL enforcement is owner/sandbox evidence,
/// not claimed from this shape test.</summary>
public sealed class MigrationShapeTests
{
    private static string UpSql()
    {
        var migration = new InitialNotificationsModule();
        var builder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        var up = typeof(InitialNotificationsModule).GetMethod(
            "Up", BindingFlags.Instance | BindingFlags.NonPublic)!;
        up.Invoke(migration, new object[] { builder });
        return string.Join("\n", builder.Operations.OfType<SqlOperation>()
            .Select(o => o.Sql));
    }

    [Fact]
    public void Every_scoped_table_gets_scope_isolation_and_platform_select()
    {
        var sql = UpSql();
        foreach (var table in new[]
        {
            "NOT_DeviceRegistrations", "NOT_NotificationEvents",
            "NOT_NotificationEventReads", "NOT_PushDeliveries",
            "NOT_NotificationPreferences",
        })
        {
            Assert.Contains($"ALTER TABLE notifications.\"{table}\" ENABLE ROW LEVEL SECURITY", sql);
            Assert.Contains($"ALTER TABLE notifications.\"{table}\" FORCE ROW LEVEL SECURITY", sql);
            Assert.Contains($"CREATE POLICY scope_isolation ON notifications.\"{table}\"", sql);
            Assert.Contains($"CREATE POLICY scope_isolation_platform_select ON notifications.\"{table}\"", sql);
        }
        // Tenant leg can never match a platform row; platform select
        // needs the platform_scope GUC.
        Assert.Contains("\"Scope\" = 'tenant'", sql);
        Assert.Contains("\"Scope\" = 'platform'", sql);
        Assert.Contains("app.platform_scope", sql);
        Assert.Contains("app.current_tenant_id", sql);
        // Cursors are system-only worker state.
        Assert.Contains("CREATE POLICY system_only ON notifications.\"NOT_PushSourceCursors\"", sql);
        // App-role grants ride along when the role exists.
        Assert.Contains("GRANT USAGE ON SCHEMA notifications TO dastarkhwan_app", sql);
    }

    [Fact]
    public void Platform_reads_table_gets_the_same_rls_shape()
    {
        var migration = new AddPlatformNotificationReads();
        var builder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        var up = typeof(AddPlatformNotificationReads).GetMethod(
            "Up", BindingFlags.Instance | BindingFlags.NonPublic)!;
        up.Invoke(migration, new object[] { builder });
        var sql = string.Join("\n", builder.Operations.OfType<SqlOperation>()
            .Select(o => o.Sql));

        // Platform-only rows (sentinel TenantId): the tenant leg can
        // never match, writes ride the system leg entered after the
        // platform.subscriptions.manage check.
        Assert.Contains(
            "ALTER TABLE notifications.\"NOT_PlatformNotificationReads\" ENABLE ROW LEVEL SECURITY", sql);
        Assert.Contains(
            "ALTER TABLE notifications.\"NOT_PlatformNotificationReads\" FORCE ROW LEVEL SECURITY", sql);
        Assert.Contains(
            "CREATE POLICY scope_isolation ON notifications.\"NOT_PlatformNotificationReads\"", sql);
        Assert.Contains(
            "CREATE POLICY scope_isolation_platform_select ON notifications.\"NOT_PlatformNotificationReads\"", sql);
        Assert.Contains("GRANT USAGE ON SCHEMA notifications TO dastarkhwan_app", sql);

        // PK is the unique (UserId, NotificationKey) key.
        var create = builder.Operations
            .OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.CreateTableOperation>()
            .Single(o => o.Name == "NOT_PlatformNotificationReads");
        Assert.Equal(
            new[] { "UserId", "NotificationKey" },
            create.PrimaryKey!.Columns);
    }
}
