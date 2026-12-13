using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Access.Migrations
{
    /// <inheritdoc />
    public partial class AccessBranchRlsLeg : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Phase 2 Lane B (D-153 §5 / D-033): the Access branch leg.
            // scope_isolation admitted tenant scope only, so every
            // branch-scoped role/assignment/audit/cache row would be
            // invisible and unwritable the moment RLS activates. The
            // branch leg admits ScopeType='branch' only when the branch
            // belongs to the session tenant (store."STO_Branches" Id =
            // ScopeId AND TenantId = tenant GUC); RolePermissions follow
            // their parent role. A branch of another tenant, a missing
            // branch, and missing/invalid tenant context all deny.
            // Guarded: Access migrates before Store on a fresh install,
            // so when store."STO_Branches" does not exist yet this is a
            // no-op and the paired Store migration
            // (AccessBranchRlsLegStore, which runs after both schemas
            // exist) applies the identical policies. On an existing
            // database both migrations run and the second is an
            // idempotent drop/recreate of the same policy text.
            // Down restores the pre-branch tenant-only policies; it is
            // fail-closed (branch rows hidden), never a widening.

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
