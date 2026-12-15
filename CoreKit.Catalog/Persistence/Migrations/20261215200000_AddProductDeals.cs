using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <summary>
    /// Deals/bundles (owner directive 2026-12-15, superseding the no-deals
    /// ruling): a deal is a product (CAT_Products.IsDeal, default false —
    /// every existing row stays a standard product) whose composition
    /// lives in CAT_DealComponents. The deal leg cascades (deleting the
    /// deal deletes its composition); the component leg restricts (a
    /// product inside a deal cannot be hard-deleted under it — the service
    /// answers catalog.product_in_deal first). Quantity is check-bounded
    /// 1..20, the write validation's bounds. RLS: template (c)
    /// child-via-parent, chaining through DealProductId to CAT_Products
    /// exactly like CAT_ProductVariants — ENABLE + FORCE + tenant_isolation
    /// in the same migration that creates the table, so the table is never
    /// unpolicied (startup inventory: catalog 13 -> 14 policied tables).
    /// Policies are not EF-modeled; the snapshot carries only the table.
    /// </summary>
    public partial class AddProductDeals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsDeal",
                schema: "catalog",
                table: "CAT_Products",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "CAT_DealComponents",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DealProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    ComponentProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    Quantity = table.Column<int>(type: "integer", nullable: false),
                    DisplayOrder = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_DealComponents", x => x.Id);
                    table.CheckConstraint("CK_CAT_DealComponents_Quantity", "\"Quantity\" >= 1 AND \"Quantity\" <= 20");
                    table.ForeignKey(
                        name: "FK_CAT_DealComponents_CAT_Products_ComponentProductId",
                        column: x => x.ComponentProductId,
                        principalSchema: "catalog",
                        principalTable: "CAT_Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CAT_DealComponents_CAT_Products_DealProductId",
                        column: x => x.DealProductId,
                        principalSchema: "catalog",
                        principalTable: "CAT_Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_DealComponents_ComponentProductId",
                schema: "catalog",
                table: "CAT_DealComponents",
                column: "ComponentProductId");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_DealComponents_DealProductId_ComponentProductId",
                schema: "catalog",
                table: "CAT_DealComponents",
                columns: new[] { "DealProductId", "ComponentProductId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CAT_DealComponents_DealProductId_DisplayOrder",
                schema: "catalog",
                table: "CAT_DealComponents",
                columns: new[] { "DealProductId", "DisplayOrder" });

            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_DealComponents\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_DealComponents\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_DealComponents\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Products\" p\n" +
                "      WHERE p.\"Id\" = \"DealProductId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Products\" p\n" +
                "      WHERE p.\"Id\" = \"DealProductId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_DealComponents\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_DealComponents\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_DealComponents\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.DropTable(
                name: "CAT_DealComponents",
                schema: "catalog");

            migrationBuilder.DropColumn(
                name: "IsDeal",
                schema: "catalog",
                table: "CAT_Products");
        }
    }
}
