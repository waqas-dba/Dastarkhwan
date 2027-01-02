using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <summary>
    /// Structured menu activity + sold out today only (2027-01-02):
    /// CAT_MenuActivityEvents is the same-transaction projection the
    /// "Changes today" feed reads (actor/branch/old/new/live/risk
    /// snapshotted at write time; deleted names survive as text).
    /// No backfill — old audit rows are never parsed or faked into
    /// activity; the feed starts empty and fills from real writes.
    /// CAT_MenuActivitySeen is the per-user seen marker. Seq is an
    /// identity column: the drawer cursor and newest-first order.
    /// SoldOutUntilUtc on CAT_MenuItems / CAT_BranchItemOverrides is
    /// the today-only expiry (tomorrow shop midnight, read-time
    /// composition, no job); null = legacy until-turned-on.
    /// RLS: tenant-direct tenant_isolation policy on both new tables
    /// in this same migration (the CAT_BranchDifferenceBatches
    /// shape; policied tables 107 -> 109, catalog policies 18 -> 20 —
    /// startup probe and inventory pins updated in the same round).
    /// Policies are not EF-modeled.
    /// Down drops both tables and the expiry columns.
    /// </summary>
    public partial class AddMenuActivityAndSoldOutExpiry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "SoldOutUntilUtc",
                schema: "catalog",
                table: "CAT_MenuItems",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SoldOutUntilUtc",
                schema: "catalog",
                table: "CAT_BranchItemOverrides",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CAT_MenuActivityEvents",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Seq = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    ActorName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    ActorRole = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: true),
                    BranchName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    Category = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Detail = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    OldValue = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    NewValue = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    IsLive = table.Column<bool>(type: "boolean", nullable: false),
                    Risk = table.Column<bool>(type: "boolean", nullable: false),
                    IsDeleted = table.Column<bool>(type: "boolean", nullable: false),
                    BatchCount = table.Column<int>(type: "integer", nullable: false),
                    TargetKind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TargetBranchId = table.Column<Guid>(type: "uuid", nullable: true),
                    TargetQuery = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_MenuActivityEvents", x => x.Seq);
                });

            migrationBuilder.CreateTable(
                name: "CAT_MenuActivitySeen",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    SeenThroughUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_MenuActivitySeen", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuActivityEvents_Id",
                schema: "catalog",
                table: "CAT_MenuActivityEvents",
                column: "Id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuActivityEvents_TenantId_Seq",
                schema: "catalog",
                table: "CAT_MenuActivityEvents",
                columns: new[] { "TenantId", "Seq" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuActivityEvents_TenantId_OccurredAtUtc",
                schema: "catalog",
                table: "CAT_MenuActivityEvents",
                columns: new[] { "TenantId", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuActivityEvents_TenantId_BranchId_OccurredAtUtc",
                schema: "catalog",
                table: "CAT_MenuActivityEvents",
                columns: new[] { "TenantId", "BranchId", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuActivitySeen_TenantId_UserId",
                schema: "catalog",
                table: "CAT_MenuActivitySeen",
                columns: new[] { "TenantId", "UserId" },
                unique: true);

            foreach (var table in new[] { "CAT_MenuActivityEvents", "CAT_MenuActivitySeen" })
            {
                migrationBuilder.Sql($"ALTER TABLE catalog.\"{table}\" ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"ALTER TABLE catalog.\"{table}\" FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"CREATE POLICY tenant_isolation ON catalog.\"{table}\"\n" +
                    "  FOR ALL\n" +
                    "  USING (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                    "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                    "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                    "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            }

            // App-role grants on THESE tables only, when the runtime
            // role already exists (the batch-table precedent; never
            // ALL TABLES — that would re-grant DELETE on the
            // append-only CAT_AuditLogs).
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON catalog.""CAT_MenuActivityEvents"" TO dastarkhwan_app';
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON catalog.""CAT_MenuActivitySeen"" TO dastarkhwan_app';
        EXECUTE 'GRANT USAGE, SELECT ON SEQUENCE catalog.""CAT_MenuActivityEvents_Seq_seq"" TO dastarkhwan_app';
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var table in new[] { "CAT_MenuActivityEvents", "CAT_MenuActivitySeen" })
            {
                migrationBuilder.Sql($"DROP POLICY IF EXISTS tenant_isolation ON catalog.\"{table}\";");
                migrationBuilder.Sql($"ALTER TABLE catalog.\"{table}\" NO FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"ALTER TABLE catalog.\"{table}\" DISABLE ROW LEVEL SECURITY;");
            }
            migrationBuilder.DropTable(
                name: "CAT_MenuActivityEvents",
                schema: "catalog");
            migrationBuilder.DropTable(
                name: "CAT_MenuActivitySeen",
                schema: "catalog");
            migrationBuilder.DropColumn(
                name: "SoldOutUntilUtc",
                schema: "catalog",
                table: "CAT_MenuItems");
            migrationBuilder.DropColumn(
                name: "SoldOutUntilUtc",
                schema: "catalog",
                table: "CAT_BranchItemOverrides");
        }
    }
}
