using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Migrations
{
    /// <inheritdoc />
    public partial class AuditRound2Identity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastPasswordResetRequestedAtUtc",
                schema: "identity",
                table: "Identity_Users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MustChangePassword",
                schema: "identity",
                table: "Identity_Users",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "PasswordResetGeneration",
                schema: "identity",
                table: "Identity_Users",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "Identity_PlatformRevokedTokens",
                schema: "identity",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    JtiHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Identity_PlatformRevokedTokens", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Identity_PlatformRevokedTokens_ExpiresAtUtc",
                schema: "identity",
                table: "Identity_PlatformRevokedTokens",
                column: "ExpiresAtUtc");

            migrationBuilder.CreateIndex(
                name: "UX_Identity_PlatformRevokedTokens_JtiHash",
                schema: "identity",
                table: "Identity_PlatformRevokedTokens",
                column: "JtiHash",
                unique: true);

            // ---- RLS tenant_isolation (D-033 pattern; policies are not
            // EF-modeled). F-08: system/platform legs sit OUTSIDE any parent
            // EXISTS so orphan cleanup/repair works under system scope while
            // tenant/no-context remains hidden.

            migrationBuilder.Sql("ALTER TABLE identity.\"Identity_PlatformRevokedTokens\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE identity.\"Identity_PlatformRevokedTokens\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON identity.\"Identity_PlatformRevokedTokens\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true')\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true');");
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT USAGE ON SCHEMA identity TO dastarkhwan_app';
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA identity TO dastarkhwan_app';
    END IF;
END
$$;");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Identity_PlatformRevokedTokens",
                schema: "identity");

            migrationBuilder.DropColumn(
                name: "LastPasswordResetRequestedAtUtc",
                schema: "identity",
                table: "Identity_Users");

            migrationBuilder.DropColumn(
                name: "MustChangePassword",
                schema: "identity",
                table: "Identity_Users");

            migrationBuilder.DropColumn(
                name: "PasswordResetGeneration",
                schema: "identity",
                table: "Identity_Users");
        }
    }
}
