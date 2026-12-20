using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.FeatureFlags.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialFeatureFlagsModule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "flags");

            migrationBuilder.CreateTable(
                name: "FLG_AuditLogs",
                schema: "flags",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FeatureKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Operation = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    BeforeJson = table.Column<string>(type: "text", nullable: true),
                    AfterJson = table.Column<string>(type: "text", nullable: true),
                    OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FLG_AuditLogs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "FLG_Features",
                schema: "flags",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    OwningModule = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Lifecycle = table.Column<int>(type: "integer", nullable: false),
                    DefaultEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    Environments = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    KillSwitch = table.Column<bool>(type: "boolean", nullable: false),
                    EntitlementKeyDependency = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    IntroducedInRelease = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    ConfigRevision = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FLG_Features", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "FLG_TenantOverrides",
                schema: "flags",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FeatureKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ChangedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ChangedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FLG_TenantOverrides", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FLG_TenantOverrides_FLG_Features_FeatureKey",
                        column: x => x.FeatureKey,
                        principalSchema: "flags",
                        principalTable: "FLG_Features",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FLG_AuditLogs_FeatureKey_OccurredAtUtc",
                schema: "flags",
                table: "FLG_AuditLogs",
                columns: new[] { "FeatureKey", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_FLG_TenantOverrides_FeatureKey_TenantId",
                schema: "flags",
                table: "FLG_TenantOverrides",
                columns: new[] { "FeatureKey", "TenantId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FLG_TenantOverrides_TenantId",
                schema: "flags",
                table: "FLG_TenantOverrides",
                column: "TenantId");

            // ---- RLS (D-033 pattern, VER-02): definitions and audit
            // are platform facts — system/platform scope only, no
            // tenant leg (evaluation reads them under the system scope
            // the service enters explicitly). Overrides are readable
            // by their owning tenant but writable only in
            // system/platform scope, so a tenant can never self-enable
            // a flag even at the database leg. Policies are not
            // EF-modeled.
            foreach (var table in new[] { "FLG_Features", "FLG_AuditLogs" })
            {
                migrationBuilder.Sql($"ALTER TABLE flags.\"{table}\" ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"ALTER TABLE flags.\"{table}\" FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"CREATE POLICY platform_isolation ON flags.\"{table}\"\n" +
                    "  FOR ALL\n" +
                    "  USING (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true')\n" +
                    "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true');");
            }
            migrationBuilder.Sql("ALTER TABLE flags.\"FLG_TenantOverrides\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE flags.\"FLG_TenantOverrides\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON flags.\"FLG_TenantOverrides\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true');");

            // App-role grants when the runtime role already exists (the
            // create-app-role.sql script remains the authority on
            // activation day; this keeps a pre-created role working).
            // Audit logs are append-only for the runtime role, and
            // flag definitions are never deleted (Retired is the
            // lifecycle end) — DELETE is revoked on both.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT USAGE ON SCHEMA flags TO dastarkhwan_app';
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA flags TO dastarkhwan_app';
        EXECUTE 'REVOKE UPDATE, DELETE ON flags.""FLG_AuditLogs"" FROM dastarkhwan_app';
        EXECUTE 'REVOKE DELETE ON flags.""FLG_Features"" FROM dastarkhwan_app';
    END IF;
END
$$;");

            // No flags are seeded (VER-02): unknown keys evaluate
            // disabled, so every flag exists only by deliberate
            // platform creation.
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Destructive: flag definitions, overrides and the audit
            // trail live only here; rolling back past this migration
            // loses them (restore from backup). Evaluation fails
            // closed on unknown keys, so gated features turn off.
            migrationBuilder.DropTable(
                name: "FLG_AuditLogs",
                schema: "flags");

            migrationBuilder.DropTable(
                name: "FLG_TenantOverrides",
                schema: "flags");

            migrationBuilder.DropTable(
                name: "FLG_Features",
                schema: "flags");
        }
    }
}
