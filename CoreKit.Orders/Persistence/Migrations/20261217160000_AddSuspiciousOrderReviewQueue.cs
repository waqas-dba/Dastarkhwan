using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSuspiciousOrderReviewQueue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SuspiciousMatchedOrderId",
                schema: "orders",
                table: "ORD_Orders",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SuspiciousMatchedOrderNumber",
                schema: "orders",
                table: "ORD_Orders",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SuspiciousReasons",
                schema: "orders",
                table: "ORD_Orders",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ORD_OrderSuspiciousReviews",
                schema: "orders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    Outcome = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ORD_OrderSuspiciousReviews", x => x.Id);
                    table.CheckConstraint("CK_ORD_OrderSuspiciousReviews_Outcome", "\"Outcome\" IN ('Genuine','CancelledAsDuplicate','CustomerContacted')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_Orders_TenantId_BranchId_OrderStatus_CreatedAtUtc",
                schema: "orders",
                table: "ORD_Orders",
                columns: new[] { "TenantId", "BranchId", "OrderStatus", "CreatedAtUtc" });

            // MVP-04 backfill: orders flagged by the legacy duplicate
            // probe carry the duplicate reason explicitly. SET
            // app.is_system first (20261216210000 precedent): FORCE RLS
            // would otherwise silently update zero rows.
            migrationBuilder.Sql("SET app.is_system = 'true';");
            migrationBuilder.Sql(
                "UPDATE orders.\"ORD_Orders\" SET \"SuspiciousReasons\" = 'duplicate' " +
                "WHERE \"IsPossibleDuplicate\" = true AND \"SuspiciousReasons\" IS NULL;");

            migrationBuilder.CreateIndex(
                name: "IX_ORD_OrderSuspiciousReviews_TenantId_OrderId_CreatedAtUtc",
                schema: "orders",
                table: "ORD_OrderSuspiciousReviews",
                columns: new[] { "TenantId", "OrderId", "CreatedAtUtc" });
            // RLS (module-owns-its-policies): ORD_OrderSuspiciousReviews is tenant-direct,
            // so it ships ENABLE + FORCE + tenant_isolation in the same
            // migration that creates it, predicate verbatim from the
            // module's existing tenant-direct tables.
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderSuspiciousReviews\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderSuspiciousReviews\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_OrderSuspiciousReviews"
                  FOR ALL
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
            // Runtime-role grant (zones/boundary precedent): default
            // privileges cover it when the role script ran first; this
            // guarded grant covers the opposite order.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON orders.""ORD_OrderSuspiciousReviews"" TO dastarkhwan_app';
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_OrderSuspiciousReviews\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderSuspiciousReviews\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderSuspiciousReviews\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.DropTable(
                name: "ORD_OrderSuspiciousReviews",
                schema: "orders");

            migrationBuilder.DropIndex(
                name: "IX_ORD_Orders_TenantId_BranchId_OrderStatus_CreatedAtUtc",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "SuspiciousMatchedOrderId",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "SuspiciousMatchedOrderNumber",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "SuspiciousReasons",
                schema: "orders",
                table: "ORD_Orders");
        }
    }
}
