using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRowLevelSecurityPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // RLS go-live gate (D-033): policies for the store schema, plan
            // docs/RLS-IMPLEMENTATION-PLAN.md §2.3/§3 — STO_Stores, STO_Branches
            // (denormalized TenantId) and STO_StoreAuditLogs use template (a); the
            // branch grandchildren and STO_StoreSlugAliases are class (b) children
            // via their parents (template (c)). Anonymous QR/slug resolution runs
            // under the system branch at activation (plan §5), never a tenant GUC.
            // Policies are not EF-modeled, so the model snapshot does not change.
            // Down drops each policy, clears FORCE and disables RLS.

            migrationBuilder.Sql("ALTER TABLE store.\"STO_Stores\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_Stores\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON store.\"STO_Stores\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_Branches\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_Branches\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON store.\"STO_Branches\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreAuditLogs\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreAuditLogs\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON store.\"STO_StoreAuditLogs\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchHours\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchHours\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON store.\"STO_BranchHours\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM store.\"STO_Branches\" p\n" +
                "      WHERE p.\"Id\" = \"BranchId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM store.\"STO_Branches\" p\n" +
                "      WHERE p.\"Id\" = \"BranchId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchSpecialHours\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchSpecialHours\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON store.\"STO_BranchSpecialHours\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM store.\"STO_Branches\" p\n" +
                "      WHERE p.\"Id\" = \"BranchId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM store.\"STO_Branches\" p\n" +
                "      WHERE p.\"Id\" = \"BranchId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchSections\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchSections\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON store.\"STO_BranchSections\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM store.\"STO_Branches\" p\n" +
                "      WHERE p.\"Id\" = \"BranchId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM store.\"STO_Branches\" p\n" +
                "      WHERE p.\"Id\" = \"BranchId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchTables\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchTables\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON store.\"STO_BranchTables\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM store.\"STO_Branches\" p\n" +
                "      WHERE p.\"Id\" = \"BranchId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM store.\"STO_Branches\" p\n" +
                "      WHERE p.\"Id\" = \"BranchId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchTableQrs\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchTableQrs\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON store.\"STO_BranchTableQrs\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM store.\"STO_Branches\" p\n" +
                "      WHERE p.\"Id\" = \"BranchId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM store.\"STO_Branches\" p\n" +
                "      WHERE p.\"Id\" = \"BranchId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreSlugAliases\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreSlugAliases\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON store.\"STO_StoreSlugAliases\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM store.\"STO_Stores\" p\n" +
                "      WHERE p.\"Id\" = \"StoreId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM store.\"STO_Stores\" p\n" +
                "      WHERE p.\"Id\" = \"StoreId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON store.\"STO_StoreSlugAliases\";");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreSlugAliases\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreSlugAliases\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON store.\"STO_BranchTableQrs\";");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchTableQrs\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchTableQrs\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON store.\"STO_BranchTables\";");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchTables\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchTables\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON store.\"STO_BranchSections\";");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchSections\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchSections\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON store.\"STO_BranchSpecialHours\";");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchSpecialHours\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchSpecialHours\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON store.\"STO_BranchHours\";");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchHours\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_BranchHours\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON store.\"STO_StoreAuditLogs\";");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreAuditLogs\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreAuditLogs\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON store.\"STO_Branches\";");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_Branches\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_Branches\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON store.\"STO_Stores\";");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_Stores\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_Stores\" DISABLE ROW LEVEL SECURITY;");
        }
    }
}
