using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <summary>
    /// Branch size prices (Q-09, 2026-12-17): CAT_BranchVariantOverrides
    /// carries one branch's different absolute price for one size/variant
    /// — the branch add-on choice price pattern applied to sizes. No
    /// backfill: no row = the one store size price everywhere, exactly
    /// today's behaviour.
    /// RLS: the new table gets the child policy in this same migration,
    /// chaining variant -> product TenantId (startup inventory: total
    /// policied tables 71 -> 72). Policies are not EF-modeled.
    /// Down drops the table (branch size prices are lost; sizes return
    /// to the one store price).
    /// </summary>
    public partial class AddBranchVariantOverrides : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CAT_BranchVariantOverrides",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    VariantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Price = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_BranchVariantOverrides", x => x.Id);
                    table.CheckConstraint("CK_CAT_BranchVariantOverrides_Price", "CAST(\"Price\" AS NUMERIC) >= 0");
                    table.ForeignKey(
                        name: "FK_CAT_BranchVariantOverrides_CAT_ProductVariants_VariantId",
                        column: x => x.VariantId,
                        principalSchema: "catalog",
                        principalTable: "CAT_ProductVariants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_BranchVariantOverrides_BranchId",
                schema: "catalog",
                table: "CAT_BranchVariantOverrides",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_BranchVariantOverrides_VariantId_BranchId",
                schema: "catalog",
                table: "CAT_BranchVariantOverrides",
                columns: new[] { "VariantId", "BranchId" },
                unique: true);

            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchVariantOverrides\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchVariantOverrides\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_BranchVariantOverrides\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_ProductVariants\" v\n" +
                "      JOIN catalog.\"CAT_Products\" p ON p.\"Id\" = v.\"ProductId\"\n" +
                "      WHERE v.\"Id\" = \"VariantId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_ProductVariants\" v\n" +
                "      JOIN catalog.\"CAT_Products\" p ON p.\"Id\" = v.\"ProductId\"\n" +
                "      WHERE v.\"Id\" = \"VariantId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_BranchVariantOverrides\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchVariantOverrides\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchVariantOverrides\" DISABLE ROW LEVEL SECURITY;");
            migrationBuilder.DropTable(
                name: "CAT_BranchVariantOverrides",
                schema: "catalog");
        }
    }
}
