using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Access.Migrations
{
    /// <inheritdoc />
    public partial class AddRowLevelSecurityPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // RLS go-live gate (D-033): policies for the access schema, plan
            // docs/RLS-IMPLEMENTATION-PLAN.md §2.3/§3 — scope-keyed tables use
            // template (b), ACCESS_RolePermissions is a class (b) child via
            // ACCESS_Roles (template (c) over the scope predicate), and
            // ACCESS_PlatformMembers is platform-only (template (d)). Policies are
            // not EF-modeled, so the model snapshot does not change. Down drops each
            // policy, clears FORCE and disables RLS.

            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_Roles\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_Roles\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY scope_isolation ON access.\"ACCESS_Roles\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR (\"ScopeType\" = 'tenant'\n" +
                "        AND \"ScopeId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid))\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR (\"ScopeType\" = 'tenant'\n" +
                "        AND \"ScopeId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid));");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_Assignments\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_Assignments\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY scope_isolation ON access.\"ACCESS_Assignments\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR (\"ScopeType\" = 'tenant'\n" +
                "        AND \"ScopeId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid))\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR (\"ScopeType\" = 'tenant'\n" +
                "        AND \"ScopeId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid));");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_AuditEntries\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_AuditEntries\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY scope_isolation ON access.\"ACCESS_AuditEntries\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR (\"ScopeType\" = 'tenant'\n" +
                "        AND \"ScopeId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid))\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR (\"ScopeType\" = 'tenant'\n" +
                "        AND \"ScopeId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid));");
            migrationBuilder.Sql("ALTER TABLE access.\"CacheInvalidations\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE access.\"CacheInvalidations\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY scope_isolation ON access.\"CacheInvalidations\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR (\"ScopeType\" = 'tenant'\n" +
                "        AND \"ScopeId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid))\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR (\"ScopeType\" = 'tenant'\n" +
                "        AND \"ScopeId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid));");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_RolePermissions\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_RolePermissions\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY scope_isolation ON access.\"ACCESS_RolePermissions\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM access.\"ACCESS_Roles\" p\n" +
                "      WHERE p.\"Id\" = \"RoleId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR (p.\"ScopeType\" = 'tenant'\n" +
                "                 AND p.\"ScopeId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid))\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM access.\"ACCESS_Roles\" p\n" +
                "      WHERE p.\"Id\" = \"RoleId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR (p.\"ScopeType\" = 'tenant'\n" +
                "                 AND p.\"ScopeId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid))\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_PlatformMembers\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_PlatformMembers\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY platform_isolation ON access.\"ACCESS_PlatformMembers\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true')\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS platform_isolation ON access.\"ACCESS_PlatformMembers\";");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_PlatformMembers\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_PlatformMembers\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS scope_isolation ON access.\"ACCESS_RolePermissions\";");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_RolePermissions\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_RolePermissions\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS scope_isolation ON access.\"CacheInvalidations\";");
            migrationBuilder.Sql("ALTER TABLE access.\"CacheInvalidations\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE access.\"CacheInvalidations\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS scope_isolation ON access.\"ACCESS_AuditEntries\";");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_AuditEntries\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_AuditEntries\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS scope_isolation ON access.\"ACCESS_Assignments\";");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_Assignments\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_Assignments\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS scope_isolation ON access.\"ACCESS_Roles\";");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_Roles\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE access.\"ACCESS_Roles\" DISABLE ROW LEVEL SECURITY;");
        }
    }
}
