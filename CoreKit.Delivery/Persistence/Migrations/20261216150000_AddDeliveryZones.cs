using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Delivery.Persistence.Migrations
{
    /// <summary>
    /// Multiple delivery zones per branch (2026-12-16): DEL_DeliveryZones
    /// (polygon ring JSON or circle radius around the branch pin), RLS
    /// tenant_isolation ENABLE+FORCE in the creating migration (startup
    /// inventory 68 -> 70 with the store boundary). Backfill: each branch's
    /// former single area becomes its legacy-origin zone — polygon mode
    /// with a stored ring becomes a polygon zone, a set radius becomes a
    /// circle zone — preserving enablement/fee (settings row untouched)
    /// and eligibility exactly. Idempotent: the partial unique index on
    /// (TenantId, BranchId) WHERE IsLegacyOrigin plus NOT EXISTS makes a
    /// retry insert nothing. The legacy geometry columns are KEPT frozen
    /// as the pre-migration record (rollback/audit); eligibility reads
    /// zones once any zone exists. Owner-applied; never run by agents
    /// against production.
    /// </summary>
    public partial class AddDeliveryZones : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DEL_DeliveryZones",
                schema: "delivery",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    ShapeType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PolygonJson = table.Column<string>(type: "text", nullable: true),
                    RadiusKm = table.Column<decimal>(type: "numeric(8,2)", precision: 8, scale: 2, nullable: true),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    IsLegacyOrigin = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DEL_DeliveryZones", x => x.Id);
                    table.CheckConstraint("CK_DEL_DeliveryZones_ShapeType", "\"ShapeType\" IN ('polygon','circle')");
                    table.CheckConstraint("CK_DEL_DeliveryZones_Shape", "(\"ShapeType\" = 'polygon' AND \"PolygonJson\" IS NOT NULL AND \"RadiusKm\" IS NULL) OR (\"ShapeType\" = 'circle' AND \"RadiusKm\" IS NOT NULL AND \"RadiusKm\" > 0 AND \"PolygonJson\" IS NULL)");
                });

            migrationBuilder.CreateIndex(
                name: "IX_DEL_DeliveryZones_TenantId_BranchId_IsActive",
                schema: "delivery",
                table: "DEL_DeliveryZones",
                columns: new[] { "TenantId", "BranchId", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "UX_DEL_DeliveryZones_LegacyOrigin",
                schema: "delivery",
                table: "DEL_DeliveryZones",
                columns: new[] { "TenantId", "BranchId" },
                unique: true,
                filter: "\"IsLegacyOrigin\"");

            migrationBuilder.Sql("ALTER TABLE delivery.\"DEL_DeliveryZones\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE delivery.\"DEL_DeliveryZones\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON delivery.\"DEL_DeliveryZones\"\n" +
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
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON delivery.""DEL_DeliveryZones"" TO dastarkhwan_app';
    END IF;
END
$$;");

            // Backfill under system scope (FORCE RLS would otherwise
            // refuse/zero the INSERT...SELECT under the runtime role).
            migrationBuilder.Sql("SET LOCAL app.is_system = 'true';");
            migrationBuilder.Sql(@"
INSERT INTO delivery.""DEL_DeliveryZones""
    (""Id"", ""TenantId"", ""BranchId"", ""Name"", ""ShapeType"", ""PolygonJson"",
     ""RadiusKm"", ""IsActive"", ""IsLegacyOrigin"", ""CreatedAtUtc"", ""CreatedBy"",
     ""UpdatedAtUtc"", ""UpdatedBy"", ""ConcurrencyStamp"")
SELECT gen_random_uuid(), s.""TenantId"", s.""BranchId"", 'Delivery area',
       CASE WHEN s.""AreaType"" = 'polygon' THEN 'polygon' ELSE 'circle' END,
       CASE WHEN s.""AreaType"" = 'polygon' THEN s.""PolygonJson"" ELSE NULL END,
       CASE WHEN s.""AreaType"" = 'polygon' THEN NULL ELSE s.""RadiusKm"" END,
       true, true, s.""CreatedAtUtc"", s.""CreatedBy"",
       s.""UpdatedAtUtc"", s.""UpdatedBy"", gen_random_uuid()
FROM delivery.""DEL_BranchDeliverySettings"" s
WHERE ((s.""AreaType"" = 'polygon' AND s.""PolygonJson"" IS NOT NULL)
       OR (s.""AreaType"" <> 'polygon' AND s.""RadiusKm"" IS NOT NULL))
  AND NOT EXISTS (SELECT 1 FROM delivery.""DEL_DeliveryZones"" z
                  WHERE z.""TenantId"" = s.""TenantId""
                    AND z.""BranchId"" = s.""BranchId""
                    AND z.""IsLegacyOrigin"")
ON CONFLICT (""TenantId"", ""BranchId"") WHERE ""IsLegacyOrigin"" DO NOTHING;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DEL_DeliveryZones",
                schema: "delivery");
        }
    }
}
