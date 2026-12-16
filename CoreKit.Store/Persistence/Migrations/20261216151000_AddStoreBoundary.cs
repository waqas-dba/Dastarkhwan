using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <summary>
    /// Store/building boundary (2026-12-16): ONE row per store (unique
    /// StoreId), circle or polygon, Store-owned and separate from branch
    /// delivery zones/pins. RLS tenant_isolation ENABLE+FORCE in the
    /// creating migration (startup inventory 68 -> 70 with delivery
    /// zones). No backfill — no boundary existed before. Owner-applied.
    /// </summary>
    public partial class AddStoreBoundary : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "STO_StoreBoundaries",
                schema: "store",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    ShapeType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CenterLatitude = table.Column<decimal>(type: "numeric(9,6)", precision: 9, scale: 6, nullable: true),
                    CenterLongitude = table.Column<decimal>(type: "numeric(9,6)", precision: 9, scale: 6, nullable: true),
                    RadiusKm = table.Column<decimal>(type: "numeric(8,2)", precision: 8, scale: 2, nullable: true),
                    PolygonJson = table.Column<string>(type: "text", nullable: true),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_STO_StoreBoundaries", x => x.Id);
                    table.CheckConstraint("CK_STO_StoreBoundaries_ShapeType", "\"ShapeType\" IN ('circle','polygon')");
                    table.CheckConstraint("CK_STO_StoreBoundaries_Shape", "(\"ShapeType\" = 'circle' AND \"CenterLatitude\" IS NOT NULL AND \"CenterLongitude\" IS NOT NULL AND \"RadiusKm\" IS NOT NULL AND CAST(\"RadiusKm\" AS NUMERIC) > 0 AND \"PolygonJson\" IS NULL) OR (\"ShapeType\" = 'polygon' AND \"PolygonJson\" IS NOT NULL AND \"RadiusKm\" IS NULL)");
                });

            migrationBuilder.CreateIndex(
                name: "IX_STO_StoreBoundaries_StoreId",
                schema: "store",
                table: "STO_StoreBoundaries",
                column: "StoreId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_STO_StoreBoundaries_TenantId",
                schema: "store",
                table: "STO_StoreBoundaries",
                column: "TenantId");

            migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreBoundaries\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreBoundaries\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON store.\"STO_StoreBoundaries\"\n" +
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
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON store.""STO_StoreBoundaries"" TO dastarkhwan_app';
    END IF;
END
$$;");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "STO_StoreBoundaries",
                schema: "store");
        }
    }
}
