using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Notifications.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformNotificationReads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NOT_PlatformNotificationReads",
                schema: "notifications",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    NotificationKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReadAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NOT_PlatformNotificationReads", x => new { x.UserId, x.NotificationKey });
                });

            migrationBuilder.CreateIndex(
                name: "IX_NOT_PlatformNotificationReads_Scope_TenantId_UserId",
                schema: "notifications",
                table: "NOT_PlatformNotificationReads",
                columns: new[] { "Scope", "TenantId", "UserId" });

            // ---- RLS (same D-033 / Lane D F-04 pattern as the
            // initial migration): rows carry Scope='platform' and
            // the AccessScope.PlatformId sentinel TenantId, so the
            // tenant leg can never match one. Named GUC paths: the
            // read-state endpoints enter the system leg only after
            // the platform.subscriptions.manage check passes
            // (FA-DB-01 check-then-scope, endpoint filter + service
            // re-check), with explicit scope/tenant/user predicates
            // on every query; the platform-scope SELECT leg mirrors
            // the other scoped tables.
            migrationBuilder.Sql("ALTER TABLE notifications.\"NOT_PlatformNotificationReads\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE notifications.\"NOT_PlatformNotificationReads\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY scope_isolation ON notifications.\"NOT_PlatformNotificationReads\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR (\"Scope\" = 'tenant'\n" +
                "        AND \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid))\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR (\"Scope\" = 'tenant'\n" +
                "        AND \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid));");
            migrationBuilder.Sql(
                "CREATE POLICY scope_isolation_platform_select ON notifications.\"NOT_PlatformNotificationReads\"\n" +
                "  FOR SELECT\n" +
                "  USING (\"Scope\" = 'platform'\n" +
                "    AND current_setting('app.platform_scope', true) = 'true');");

            // App-role grants when the runtime role already exists
            // (the create-app-role.sql script remains the authority
            // on activation day; this keeps a pre-created role
            // working — same block as the initial migration).
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT USAGE ON SCHEMA notifications TO dastarkhwan_app';
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA notifications TO dastarkhwan_app';
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NOT_PlatformNotificationReads",
                schema: "notifications");
        }
    }
}
