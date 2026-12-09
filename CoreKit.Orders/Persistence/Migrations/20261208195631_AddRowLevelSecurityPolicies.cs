using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRowLevelSecurityPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // RLS go-live gate (D-033): policies for the orders schema, shipped in
            // the module's own migrations at build time (design SS9). Classification
            // per docs/database/RLS-IMPLEMENTATION-PLAN.md SS2.3 style: ORD_Orders
            // and ORD_OrderCounters are (a) tenant-direct; ORD_OrderItems,
            // ORD_OrderStatusHistory and ORD_OrderPayments are (c) child via
            // EXISTS-over-parent (ORD_Orders); ORD_OrderItemModifiers is (c) two-hop
            // via ORD_OrderItems -> ORD_Orders. Runtime stays gated by
            // Access:Rls:Enabled (default false), exactly as the other modules'
            // policy migrations. Policies are not EF-modeled, so the model snapshot
            // does not change. Down drops each policy, clears FORCE and disables RLS.
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_Orders\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_Orders\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_Orders"
                  FOR ALL
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderCounters\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderCounters\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_OrderCounters"
                  FOR ALL
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderItems\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderItems\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_OrderItems"
                  FOR ALL
                  USING (EXISTS (
                SELECT 1 FROM orders."ORD_Orders" p
                WHERE p."Id" = "OrderId"
                AND (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                ))
                  WITH CHECK (EXISTS (
                SELECT 1 FROM orders."ORD_Orders" p
                WHERE p."Id" = "OrderId"
                AND (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                ));
                """);
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderItemModifiers\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderItemModifiers\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_OrderItemModifiers"
                  FOR ALL
                  USING (EXISTS (
                SELECT 1 FROM orders."ORD_OrderItems" m
                JOIN orders."ORD_Orders" p ON p."Id" = m."OrderId"
                WHERE m."Id" = "OrderItemId"
                AND (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                ))
                  WITH CHECK (EXISTS (
                SELECT 1 FROM orders."ORD_OrderItems" m
                JOIN orders."ORD_Orders" p ON p."Id" = m."OrderId"
                WHERE m."Id" = "OrderItemId"
                AND (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                ));
                """);
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderStatusHistory\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderStatusHistory\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_OrderStatusHistory"
                  FOR ALL
                  USING (EXISTS (
                SELECT 1 FROM orders."ORD_Orders" p
                WHERE p."Id" = "OrderId"
                AND (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                ))
                  WITH CHECK (EXISTS (
                SELECT 1 FROM orders."ORD_Orders" p
                WHERE p."Id" = "OrderId"
                AND (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                ));
                """);
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderPayments\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderPayments\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_OrderPayments"
                  FOR ALL
                  USING (EXISTS (
                SELECT 1 FROM orders."ORD_Orders" p
                WHERE p."Id" = "OrderId"
                AND (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                ))
                  WITH CHECK (EXISTS (
                SELECT 1 FROM orders."ORD_Orders" p
                WHERE p."Id" = "OrderId"
                AND (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                ));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_OrderPayments\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderPayments\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderPayments\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_OrderStatusHistory\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderStatusHistory\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderStatusHistory\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_OrderItemModifiers\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderItemModifiers\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderItemModifiers\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_OrderItems\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderItems\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderItems\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_OrderCounters\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderCounters\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderCounters\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_Orders\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_Orders\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_Orders\" DISABLE ROW LEVEL SECURITY;");
        }
    }
}
