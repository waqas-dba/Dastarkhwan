using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <summary>
    /// Deal composition snapshot on order lines (2026-12-15): a deal line
    /// carries its frozen components (name + quantity per deal) so the
    /// kitchen knows what to make — the ORD_OrderItemModifiers shape.
    /// RLS: template (c) two-hop child-via-parent (OrderItemId ->
    /// ORD_OrderItems -> ORD_Orders), ENABLE + FORCE + tenant_isolation in
    /// the creating migration (startup inventory: orders 12 -> 13 policied
    /// tables). Policies are not EF-modeled.
    /// </summary>
    public partial class AddOrderItemDealComponents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ORD_OrderItemDealComponents",
                schema: "orders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    ComponentName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Quantity = table.Column<int>(type: "integer", nullable: false),
                    DisplayOrder = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ORD_OrderItemDealComponents", x => x.Id);
                    table.CheckConstraint("CK_ORD_OrderItemDealComponents_Quantity", "\"Quantity\" >= 1 AND \"Quantity\" <= 20");
                    table.ForeignKey(
                        name: "FK_ORD_OrderItemDealComponents_ORD_OrderItems_OrderItemId",
                        column: x => x.OrderItemId,
                        principalSchema: "orders",
                        principalTable: "ORD_OrderItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_OrderItemDealComponents_OrderItemId",
                schema: "orders",
                table: "ORD_OrderItemDealComponents",
                column: "OrderItemId");

            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderItemDealComponents\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderItemDealComponents\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON orders.\"ORD_OrderItemDealComponents\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM orders.\"ORD_OrderItems\" m\n" +
                "      JOIN orders.\"ORD_Orders\" p ON p.\"Id\" = m.\"OrderId\"\n" +
                "      WHERE m.\"Id\" = \"OrderItemId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM orders.\"ORD_OrderItems\" m\n" +
                "      JOIN orders.\"ORD_Orders\" p ON p.\"Id\" = m.\"OrderId\"\n" +
                "      WHERE m.\"Id\" = \"OrderItemId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_OrderItemDealComponents\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderItemDealComponents\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderItemDealComponents\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.DropTable(
                name: "ORD_OrderItemDealComponents",
                schema: "orders");
        }
    }
}
