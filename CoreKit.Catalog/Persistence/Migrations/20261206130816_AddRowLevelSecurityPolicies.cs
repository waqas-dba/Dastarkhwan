using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRowLevelSecurityPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // RLS go-live gate (D-033): policies for the catalog schema — the module
            // the refreshed gate package had omitted (audit F-02). Classification per
            // plan docs/RLS-IMPLEMENTATION-PLAN.md §2.3 (audit §D.6): five direct
            // tenant-keyed tables use template (a); eight children use template (c),
            // including the two two-hop chains CAT_Modifiers (via CAT_ModifierGroups
            // -> CAT_Products) and CAT_BranchItemOverrides (via CAT_MenuItems ->
            // CAT_Menus; its BranchId is a cross-schema value with no FK, so the
            // tenant chain runs through the menu item only). The anonymous public
            // menu resolver reaches CAT_PublishedMenus through the system branch at
            // activation (plan §5), never a tenant GUC. Policies are not EF-modeled,
            // so the model snapshot does not change. Down drops each policy, clears
            // FORCE and disables RLS.

            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_Products\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_Products\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_Products\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_Menus\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_Menus\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_Menus\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_PublishedMenus\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_PublishedMenus\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_PublishedMenus\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ImportSessions\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ImportSessions\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_ImportSessions\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_AuditLogs\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_AuditLogs\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_AuditLogs\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_MenuSections\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_MenuSections\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_MenuSections\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Menus\" p\n" +
                "      WHERE p.\"Id\" = \"MenuId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Menus\" p\n" +
                "      WHERE p.\"Id\" = \"MenuId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_MenuItems\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_MenuItems\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_MenuItems\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Menus\" p\n" +
                "      WHERE p.\"Id\" = \"MenuId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Menus\" p\n" +
                "      WHERE p.\"Id\" = \"MenuId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_MenuBranches\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_MenuBranches\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_MenuBranches\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Menus\" p\n" +
                "      WHERE p.\"Id\" = \"MenuId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Menus\" p\n" +
                "      WHERE p.\"Id\" = \"MenuId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ProductVariants\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ProductVariants\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_ProductVariants\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Products\" p\n" +
                "      WHERE p.\"Id\" = \"ProductId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Products\" p\n" +
                "      WHERE p.\"Id\" = \"ProductId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ModifierGroups\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ModifierGroups\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_ModifierGroups\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Products\" p\n" +
                "      WHERE p.\"Id\" = \"ProductId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Products\" p\n" +
                "      WHERE p.\"Id\" = \"ProductId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_Modifiers\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_Modifiers\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_Modifiers\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_ModifierGroups\" m\n" +
                "      JOIN catalog.\"CAT_Products\" t ON t.\"Id\" = m.\"ProductId\"\n" +
                "      WHERE m.\"Id\" = \"GroupId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR t.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_ModifierGroups\" m\n" +
                "      JOIN catalog.\"CAT_Products\" t ON t.\"Id\" = m.\"ProductId\"\n" +
                "      WHERE m.\"Id\" = \"GroupId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR t.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchItemOverrides\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchItemOverrides\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_BranchItemOverrides\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_MenuItems\" m\n" +
                "      JOIN catalog.\"CAT_Menus\" t ON t.\"Id\" = m.\"MenuId\"\n" +
                "      WHERE m.\"Id\" = \"MenuItemId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR t.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_MenuItems\" m\n" +
                "      JOIN catalog.\"CAT_Menus\" t ON t.\"Id\" = m.\"MenuId\"\n" +
                "      WHERE m.\"Id\" = \"MenuItemId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR t.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ImportRows\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ImportRows\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_ImportRows\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_ImportSessions\" p\n" +
                "      WHERE p.\"Id\" = \"SessionId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_ImportSessions\" p\n" +
                "      WHERE p.\"Id\" = \"SessionId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_ImportRows\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ImportRows\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ImportRows\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_BranchItemOverrides\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchItemOverrides\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchItemOverrides\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_Modifiers\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_Modifiers\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_Modifiers\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_ModifierGroups\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ModifierGroups\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ModifierGroups\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_ProductVariants\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ProductVariants\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ProductVariants\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_MenuBranches\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_MenuBranches\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_MenuBranches\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_MenuItems\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_MenuItems\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_MenuItems\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_MenuSections\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_MenuSections\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_MenuSections\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_AuditLogs\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_AuditLogs\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_AuditLogs\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_ImportSessions\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ImportSessions\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ImportSessions\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_PublishedMenus\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_PublishedMenus\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_PublishedMenus\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_Menus\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_Menus\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_Menus\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_Products\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_Products\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_Products\" DISABLE ROW LEVEL SECURITY;");
        }
    }
}
