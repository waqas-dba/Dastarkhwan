using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Mvp15TenantAlertReadsDedupe : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "Kind",
                schema: "subscription",
                table: "SUB_TenantAlerts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(16)",
                oldMaxLength: 16);

            migrationBuilder.AddColumn<string>(
                name: "DedupeKey",
                schema: "subscription",
                table: "SUB_TenantAlerts",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SUB_TenantAlertReads",
                schema: "subscription",
                columns: table => new
                {
                    AlertId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReadAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_TenantAlertReads", x => new { x.AlertId, x.UserId });
                    table.ForeignKey(
                        name: "FK_SUB_TenantAlertReads_SUB_TenantAlerts_AlertId",
                        column: x => x.AlertId,
                        principalSchema: "subscription",
                        principalTable: "SUB_TenantAlerts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_TenantAlerts_DedupeKey",
                schema: "subscription",
                table: "SUB_TenantAlerts",
                column: "DedupeKey",
                unique: true,
                filter: "\"DedupeKey\" IS NOT NULL");

            // MVP-15 RLS: tenant-direct reads table, same predicate as
            // SUB_TenantAlerts (module-owns-its-policies).
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_TenantAlertReads\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_TenantAlertReads\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON subscription."SUB_TenantAlertReads"
                  FOR ALL
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);


            // Runtime-role grant (zones/boundary precedent).
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON subscription.""SUB_TenantAlertReads"" TO dastarkhwan_app';
    END IF;
END
$$;");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_TenantAlertReads_TenantId_UserId",
                schema: "subscription",
                table: "SUB_TenantAlertReads",
                columns: new[] { "TenantId", "UserId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SUB_TenantAlertReads",
                schema: "subscription");

            migrationBuilder.DropIndex(
                name: "IX_SUB_TenantAlerts_DedupeKey",
                schema: "subscription",
                table: "SUB_TenantAlerts");

            migrationBuilder.DropColumn(
                name: "DedupeKey",
                schema: "subscription",
                table: "SUB_TenantAlerts");

            migrationBuilder.AlterColumn<string>(
                name: "Kind",
                schema: "subscription",
                table: "SUB_TenantAlerts",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32);
        }
    }
}
