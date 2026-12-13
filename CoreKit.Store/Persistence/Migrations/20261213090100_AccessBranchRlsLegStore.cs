using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AccessBranchRlsLegStore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Phase 2 Lane B (D-153 §5 / D-033): paired half of the
            // Access branch leg. Store migrates after Access in the
            // startup order, so by the time this runs both
            // access."ACCESS_Roles" and store."STO_Branches" exist on a
            // fresh install and the branch leg can reference the branch
            // table. The SQL is identical to the Access migration
            // (AccessBranchRlsLeg) and idempotent (drop/recreate), so
            // whichever order an existing database migrates the two
            // modules in, the end state is the same five policies.
            // Down restores the tenant-only policies (fail-closed);
            // roll back BOTH paired migrations to fully revert.

            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF to_regclass('store.""STO_Branches""') IS NULL
       OR to_regclass('access.""ACCESS_Roles""') IS NULL THEN
        RETURN;
    END IF;
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation ON access.""ACCESS_Roles"";';
        EXECUTE 'CREATE POLICY scope_isolation ON access.""ACCESS_Roles"" FOR ALL USING (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)
        OR (""ScopeType"" = ''branch''
            AND EXISTS (SELECT 1 FROM store.""STO_Branches"" b
                        WHERE b.""Id"" = ""ScopeId""
                          AND b.""TenantId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid))) WITH CHECK (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)
        OR (""ScopeType"" = ''branch''
            AND EXISTS (SELECT 1 FROM store.""STO_Branches"" b
                        WHERE b.""Id"" = ""ScopeId""
                          AND b.""TenantId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)));';
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation ON access.""ACCESS_Assignments"";';
        EXECUTE 'CREATE POLICY scope_isolation ON access.""ACCESS_Assignments"" FOR ALL USING (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)
        OR (""ScopeType"" = ''branch''
            AND EXISTS (SELECT 1 FROM store.""STO_Branches"" b
                        WHERE b.""Id"" = ""ScopeId""
                          AND b.""TenantId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid))) WITH CHECK (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)
        OR (""ScopeType"" = ''branch''
            AND EXISTS (SELECT 1 FROM store.""STO_Branches"" b
                        WHERE b.""Id"" = ""ScopeId""
                          AND b.""TenantId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)));';
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation ON access.""ACCESS_AuditEntries"";';
        EXECUTE 'CREATE POLICY scope_isolation ON access.""ACCESS_AuditEntries"" FOR ALL USING (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)
        OR (""ScopeType"" = ''branch''
            AND EXISTS (SELECT 1 FROM store.""STO_Branches"" b
                        WHERE b.""Id"" = ""ScopeId""
                          AND b.""TenantId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid))) WITH CHECK (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)
        OR (""ScopeType"" = ''branch''
            AND EXISTS (SELECT 1 FROM store.""STO_Branches"" b
                        WHERE b.""Id"" = ""ScopeId""
                          AND b.""TenantId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)));';
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation ON access.""CacheInvalidations"";';
        EXECUTE 'CREATE POLICY scope_isolation ON access.""CacheInvalidations"" FOR ALL USING (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)
        OR (""ScopeType"" = ''branch''
            AND EXISTS (SELECT 1 FROM store.""STO_Branches"" b
                        WHERE b.""Id"" = ""ScopeId""
                          AND b.""TenantId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid))) WITH CHECK (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)
        OR (""ScopeType"" = ''branch''
            AND EXISTS (SELECT 1 FROM store.""STO_Branches"" b
                        WHERE b.""Id"" = ""ScopeId""
                          AND b.""TenantId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)));';
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation ON access.""ACCESS_RolePermissions"";';
        EXECUTE 'CREATE POLICY scope_isolation ON access.""ACCESS_RolePermissions"" FOR ALL USING (EXISTS (SELECT 1 FROM access.""ACCESS_Roles"" p WHERE p.""Id"" = ""RoleId"" AND (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (p.""ScopeType"" = ''tenant''
            AND p.""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)
        OR (p.""ScopeType"" = ''branch''
            AND EXISTS (SELECT 1 FROM store.""STO_Branches"" b
                        WHERE b.""Id"" = p.""ScopeId""
                          AND b.""TenantId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid))))) WITH CHECK (EXISTS (SELECT 1 FROM access.""ACCESS_Roles"" p WHERE p.""Id"" = ""RoleId"" AND (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (p.""ScopeType"" = ''tenant''
            AND p.""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)
        OR (p.""ScopeType"" = ''branch''
            AND EXISTS (SELECT 1 FROM store.""STO_Branches"" b
                        WHERE b.""Id"" = p.""ScopeId""
                          AND b.""TenantId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)))));';
END
$$;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF to_regclass('access.""ACCESS_Roles""') IS NULL THEN
        RETURN;
    END IF;
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation ON access.""ACCESS_Roles"";';
        EXECUTE 'CREATE POLICY scope_isolation ON access.""ACCESS_Roles"" FOR ALL USING (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)) WITH CHECK (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid));';
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation ON access.""ACCESS_Assignments"";';
        EXECUTE 'CREATE POLICY scope_isolation ON access.""ACCESS_Assignments"" FOR ALL USING (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)) WITH CHECK (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid));';
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation ON access.""ACCESS_AuditEntries"";';
        EXECUTE 'CREATE POLICY scope_isolation ON access.""ACCESS_AuditEntries"" FOR ALL USING (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)) WITH CHECK (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid));';
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation ON access.""CacheInvalidations"";';
        EXECUTE 'CREATE POLICY scope_isolation ON access.""CacheInvalidations"" FOR ALL USING (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)) WITH CHECK (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (""ScopeType"" = ''tenant''
            AND ""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid));';
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation ON access.""ACCESS_RolePermissions"";';
        EXECUTE 'CREATE POLICY scope_isolation ON access.""ACCESS_RolePermissions"" FOR ALL USING (EXISTS (SELECT 1 FROM access.""ACCESS_Roles"" p WHERE p.""Id"" = ""RoleId"" AND (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (p.""ScopeType"" = ''tenant''
            AND p.""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid)))) WITH CHECK (EXISTS (SELECT 1 FROM access.""ACCESS_Roles"" p WHERE p.""Id"" = ""RoleId"" AND (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true''
        OR (p.""ScopeType"" = ''tenant''
            AND p.""ScopeId"" = nullif(current_setting(''app.current_tenant_id'', true), '''')::uuid))));';
END
$$;
");
        }
    }
}
