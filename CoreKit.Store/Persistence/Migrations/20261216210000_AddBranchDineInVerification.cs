using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <summary>
    /// Branch dine-in verification + normalized table/section names
    /// (table ordering, 2026-12-16):
    ///  - STO_BranchDineInVerifications: ONE row per branch (unique
    ///    BranchId), area disabled|radius|polygon XOR, policy
    ///    qr_only|check|strict, absent row = disabled + qr_only.
    ///    RLS tenant_isolation ENABLE+FORCE in the creating migration
    ///    (boundary precedent; policied inventory 70 -&gt; 71). No
    ///    backfill — verification starts off everywhere.
    ///  - NormalizedName on STO_BranchTables / STO_BranchSections
    ///    (trim + collapse whitespace + upper — the service rule,
    ///    restated in SQL), backfilled, then the unique indexes move
    ///    from (BranchId, Name) to (BranchId, NormalizedName) keeping
    ///    each surface's existing rule (tables: active only;
    ///    sections: all rows). If two existing names normalize to the
    ///    same value the migration FAILS LOUDLY naming the conflicts
    ///    — it never silently merges or renames a table; rename one
    ///    of each pair in the app, then re-apply. Owner-applied; the
    ///    NormalizedName SQL is idempotent so a re-run after fixing
    ///    duplicates (or a partial apply) is safe. Legacy NULL/blank
    ///    names are repaired to a deterministic unique fallback
    ///    ('Table '/'Section ' + id prefix) before the backfill —
    ///    they predate the required-name validation and must not
    ///    abort startup (owner database, 2026-12-17).
    /// </summary>
    public partial class AddBranchDineInVerification : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // FORCE RLS on STO_BranchTables/STO_BranchSections hides
            // existing rows from the backfill UPDATEs and the conflict
            // check below when the migration connection carries no
            // tenant/system setting — NormalizedName then stays NULL
            // and SET NOT NULL aborts (same class as the catalog
            // ReusableAddonGroups fix, 2026-12-16). The setting is
            // session-scoped; Npgsql resets pooled connections.
            migrationBuilder.Sql("SET app.is_system = 'true';");

            migrationBuilder.CreateTable(
                name: "STO_BranchDineInVerifications",
                schema: "store",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    AreaMode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Policy = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CenterLatitude = table.Column<decimal>(type: "numeric(9,6)", precision: 9, scale: 6, nullable: true),
                    CenterLongitude = table.Column<decimal>(type: "numeric(9,6)", precision: 9, scale: 6, nullable: true),
                    RadiusMeters = table.Column<int>(type: "integer", nullable: true),
                    PolygonJson = table.Column<string>(type: "text", nullable: true),
                    MaxAccuracyMeters = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_STO_BranchDineInVerifications", x => x.Id);
                    table.CheckConstraint("CK_STO_BranchDineInVerifications_AreaMode", "\"AreaMode\" IN ('disabled','radius','polygon')");
                    table.CheckConstraint("CK_STO_BranchDineInVerifications_CenterRange", "(\"CenterLatitude\" IS NULL OR (CAST(\"CenterLatitude\" AS NUMERIC) >= -90 AND CAST(\"CenterLatitude\" AS NUMERIC) <= 90)) AND (\"CenterLongitude\" IS NULL OR (CAST(\"CenterLongitude\" AS NUMERIC) >= -180 AND CAST(\"CenterLongitude\" AS NUMERIC) <= 180))");
                    table.CheckConstraint("CK_STO_BranchDineInVerifications_MaxAccuracy", "\"MaxAccuracyMeters\" >= 10 AND \"MaxAccuracyMeters\" <= 1000");
                    table.CheckConstraint("CK_STO_BranchDineInVerifications_Policy", "\"Policy\" IN ('qr_only','check','strict')");
                    table.CheckConstraint("CK_STO_BranchDineInVerifications_PolicyArea", "\"Policy\" = 'qr_only' OR \"AreaMode\" <> 'disabled'");
                    table.CheckConstraint("CK_STO_BranchDineInVerifications_Shape", "(\"AreaMode\" = 'disabled' AND \"CenterLatitude\" IS NULL AND \"CenterLongitude\" IS NULL AND \"RadiusMeters\" IS NULL AND \"PolygonJson\" IS NULL) OR (\"AreaMode\" = 'radius' AND \"CenterLatitude\" IS NOT NULL AND \"CenterLongitude\" IS NOT NULL AND \"RadiusMeters\" IS NOT NULL AND \"RadiusMeters\" >= 10 AND \"RadiusMeters\" <= 5000 AND \"PolygonJson\" IS NULL) OR (\"AreaMode\" = 'polygon' AND \"PolygonJson\" IS NOT NULL AND \"CenterLatitude\" IS NULL AND \"CenterLongitude\" IS NULL AND \"RadiusMeters\" IS NULL)");
                });

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchDineInVerifications_BranchId",
                schema: "store",
                table: "STO_BranchDineInVerifications",
                column: "BranchId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchDineInVerifications_TenantId",
                schema: "store",
                table: "STO_BranchDineInVerifications",
                column: "TenantId");

            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchDineInVerifications\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchDineInVerifications\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON store.\"STO_BranchDineInVerifications\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON store.""STO_BranchDineInVerifications"" TO dastarkhwan_app';
    END IF;
END
$$;");

            // NormalizedName: add nullable, backfill with the service
            // rule (trim, collapse whitespace runs to one space,
            // upper), refuse loudly on conflicts, then NOT NULL and
            // the index swap. PostgreSQL \s is narrower than .NET
            // whitespace (no exotic Unicode spaces) — names carrying
            // those normalize identically on every future write via
            // the service; only a pre-existing exotic-space duplicate
            // pair could slip the backfill check, and the unique
            // index still arbitrates from then on.
            //
            // Legacy NULL/blank names (found on the owner's database
            // 2026-12-17: btrim(NULL) is NULL, so the backfill left
            // NormalizedName NULL and SET NOT NULL aborted startup):
            // current validation requires a non-blank name on every
            // write, so these rows predate it. Repair Name itself to
            // a deterministic unique fallback first — the row then
            // displays honestly in the UI and can be renamed there —
            // and treat a blank NormalizedName left by a partial
            // earlier run the same as NULL. Genuine duplicate names
            // still hit the conflict check below and fail loudly.
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_BranchSections\" ADD COLUMN IF NOT EXISTS \"NormalizedName\" character varying(160);");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_BranchTables\" ADD COLUMN IF NOT EXISTS \"NormalizedName\" character varying(160);");
            migrationBuilder.Sql(
                "UPDATE store.\"STO_BranchSections\" SET \"Name\" = 'Section ' || left(\"Id\"::text, 12) WHERE \"Name\" IS NULL OR btrim(\"Name\") = '';");
            migrationBuilder.Sql(
                "UPDATE store.\"STO_BranchTables\" SET \"Name\" = 'Table ' || left(\"Id\"::text, 12) WHERE \"Name\" IS NULL OR btrim(\"Name\") = '';");
            migrationBuilder.Sql(
                "UPDATE store.\"STO_BranchSections\" SET \"NormalizedName\" = upper(regexp_replace(btrim(\"Name\"), '\\s+', ' ', 'g')) WHERE \"NormalizedName\" IS NULL OR btrim(\"NormalizedName\") = '';");
            migrationBuilder.Sql(
                "UPDATE store.\"STO_BranchTables\" SET \"NormalizedName\" = upper(regexp_replace(btrim(\"Name\"), '\\s+', ' ', 'g')) WHERE \"NormalizedName\" IS NULL OR btrim(\"NormalizedName\") = '';");
            migrationBuilder.Sql(@"
DO $$
DECLARE conflicts text;
BEGIN
    SELECT string_agg(detail, '; ') INTO conflicts FROM (
        SELECT 'section ""' || ""NormalizedName"" || '"" x' || count(*)::text AS detail
        FROM store.""STO_BranchSections""
        GROUP BY ""BranchId"", ""NormalizedName"" HAVING count(*) > 1
        UNION ALL
        SELECT 'active table ""' || ""NormalizedName"" || '"" x' || count(*)::text
        FROM store.""STO_BranchTables"" WHERE ""IsActive""
        GROUP BY ""BranchId"", ""NormalizedName"" HAVING count(*) > 1
    ) dup;
    IF conflicts IS NOT NULL THEN
        RAISE EXCEPTION 'NormalizedName conflicts must be renamed before this migration can apply (nothing was merged): %', conflicts;
    END IF;
END
$$;");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_BranchSections\" ALTER COLUMN \"NormalizedName\" SET NOT NULL;");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_BranchTables\" ALTER COLUMN \"NormalizedName\" SET NOT NULL;");
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS store.\"IX_STO_BranchSections_BranchId_Name\";");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_STO_BranchSections_BranchId_NormalizedName\" ON store.\"STO_BranchSections\" (\"BranchId\", \"NormalizedName\");");
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS store.\"IX_STO_BranchTables_BranchId_Name\";");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_STO_BranchTables_BranchId_NormalizedName\" ON store.\"STO_BranchTables\" (\"BranchId\", \"NormalizedName\") WHERE \"IsActive\";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS store.\"IX_STO_BranchTables_BranchId_NormalizedName\";");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_STO_BranchTables_BranchId_Name\" ON store.\"STO_BranchTables\" (\"BranchId\", \"Name\") WHERE \"IsActive\";");
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS store.\"IX_STO_BranchSections_BranchId_NormalizedName\";");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_STO_BranchSections_BranchId_Name\" ON store.\"STO_BranchSections\" (\"BranchId\", \"Name\");");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_BranchTables\" DROP COLUMN IF EXISTS \"NormalizedName\";");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_BranchSections\" DROP COLUMN IF EXISTS \"NormalizedName\";");
            migrationBuilder.DropTable(
                name: "STO_BranchDineInVerifications",
                schema: "store");
        }
    }
}
