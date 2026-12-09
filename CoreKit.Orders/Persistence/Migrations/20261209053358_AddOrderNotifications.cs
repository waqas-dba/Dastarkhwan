using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ORD_OrderNotifications",
                schema: "orders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderNumber = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Channel = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    OrderType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Total = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReadAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ORD_OrderNotifications", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_OrderNotifications_TenantId_ReadAtUtc_CreatedAtUtc",
                schema: "orders",
                table: "ORD_OrderNotifications",
                columns: new[] { "TenantId", "ReadAtUtc", "CreatedAtUtc" });

            // RLS go-live gate (D-033/D-119): the module ships its RLS policy
            // in the same migration that creates its table (the module-owns-
            // its-policies rule). ORD_OrderNotifications is classification
            // (a) tenant-direct (TenantId on the row), so its policy is the
            // ORD_Orders predicate shape verbatim. This takes the forced-RLS
            // total 45 → 46. Runtime stays gated by Access:Rls:Enabled
            // (default false), exactly as the other policy migrations.
            // Policies are not EF-modeled, so the model snapshot does not
            // change for this part. Down drops the policy first.
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderNotifications\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderNotifications\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_OrderNotifications"
                  FOR ALL
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_OrderNotifications\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderNotifications\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderNotifications\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.DropTable(
                name: "ORD_OrderNotifications",
                schema: "orders");
        }
    }
}
