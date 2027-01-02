using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <summary>
    /// Prices smart batch (2027-01-02): CAT_BranchDifferenceBatches is
    /// the batch idempotency record — client key (unique per tenant),
    /// payload fingerprint, and the exact result JSON a replay returns.
    /// No backfill: no row = the key was never applied. The record lands
    /// in the same transaction as the difference changes it records.
    /// RLS: tenant-direct tenant_isolation policy in this same migration
    /// (the CAT_Products shape; policied tables 106 -> 107, catalog
    /// policies 17 -> 18 — startup probe and inventory pins updated in
    /// the same round). Policies are not EF-modeled.
    /// Down drops the table (idempotency records are lost; a replayed
    /// key after a re-applied Up would apply again — the recorded
    /// difference state itself is untouched).
    /// </summary>
    public partial class AddBranchDifferenceBatches : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CAT_BranchDifferenceBatches",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    MenuId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetBranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    RequestFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ResultJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_BranchDifferenceBatches", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_BranchDifferenceBatches_TenantId_IdempotencyKey",
                schema: "catalog",
                table: "CAT_BranchDifferenceBatches",
                columns: new[] { "TenantId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CAT_BranchDifferenceBatches_TenantId_StoreId",
                schema: "catalog",
                table: "CAT_BranchDifferenceBatches",
                columns: new[] { "TenantId", "StoreId" });

            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchDifferenceBatches\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchDifferenceBatches\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_BranchDifferenceBatches\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");

            // App-role grant on THIS table only when the runtime role
            // already exists (the create-app-role script remains the
            // authority on activation day). Deliberately not ALL TABLES
            // in schema: that would re-grant DELETE on the append-only
            // CAT_AuditLogs (F-08).
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON catalog.""CAT_BranchDifferenceBatches"" TO dastarkhwan_app';
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_BranchDifferenceBatches\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchDifferenceBatches\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchDifferenceBatches\" DISABLE ROW LEVEL SECURITY;");
            migrationBuilder.DropTable(
                name: "CAT_BranchDifferenceBatches",
                schema: "catalog");
        }
    }
}
