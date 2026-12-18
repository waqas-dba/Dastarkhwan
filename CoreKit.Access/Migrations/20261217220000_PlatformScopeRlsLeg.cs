using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Access.Migrations
{
    /// <inheritdoc />
    public partial class PlatformScopeRlsLeg : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // FA-DB-01: split the platform RLS legs. app.is_platform_admin
            // is DB-confirmed-administrator only (RlsMiddleware); the
            // check-then-scope platform endpoint leg now arrives as
            // app.platform_scope and is admitted ONLY on platform-plane
            // rows: ScopeType='platform' Access scope rows (and their role
            // permissions) plus ACCESS_PlatformMembers. Tenant/branch rows
            // gain no platform_scope leg, so a limited platform permission
            // can no longer read tenant data at the DB layer. Guarded like
            // AccessBranchRlsLeg: Access migrates before Store, so on a
            // fresh install this no-ops and the paired Store migration
            // (PlatformScopeRlsLegStore) applies the identical policies
            // once both schemas exist; on an existing database the second
            // run is an idempotent drop/recreate.
            // FA-DB-01 must-fix amend: the platform_scope leg is SELECT-only
            // (separate *_platform_select policies). Writes never ride it:
            // after a specific platform permission passes, the endpoint
            // filter/service enters RLS system scope for the handler
            // (subscriptions incl. money corrections, tenants, orders,
            // access/staff incl. members-manage, identity users), so a
            // read-only or narrow platform permission cannot write Access
            // rows at the DB layer, and limited staff still work under
            // FORCE RLS. The membership-only self read keeps using the
            // SELECT leg.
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
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation_platform_select ON access.""ACCESS_Roles"";';
        EXECUTE 'CREATE POLICY scope_isolation_platform_select ON access.""ACCESS_Roles"" FOR SELECT USING ((""ScopeType"" = ''platform''
            AND current_setting(''app.platform_scope'', true) = ''true''));';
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
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation_platform_select ON access.""ACCESS_Assignments"";';
        EXECUTE 'CREATE POLICY scope_isolation_platform_select ON access.""ACCESS_Assignments"" FOR SELECT USING ((""ScopeType"" = ''platform''
            AND current_setting(''app.platform_scope'', true) = ''true''));';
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
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation_platform_select ON access.""ACCESS_AuditEntries"";';
        EXECUTE 'CREATE POLICY scope_isolation_platform_select ON access.""ACCESS_AuditEntries"" FOR SELECT USING ((""ScopeType"" = ''platform''
            AND current_setting(''app.platform_scope'', true) = ''true''));';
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
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation_platform_select ON access.""CacheInvalidations"";';
        EXECUTE 'CREATE POLICY scope_isolation_platform_select ON access.""CacheInvalidations"" FOR SELECT USING ((""ScopeType"" = ''platform''
            AND current_setting(''app.platform_scope'', true) = ''true''));';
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
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation_platform_select ON access.""ACCESS_RolePermissions"";';
        EXECUTE 'CREATE POLICY scope_isolation_platform_select ON access.""ACCESS_RolePermissions"" FOR SELECT USING (EXISTS (SELECT 1 FROM access.""ACCESS_Roles"" p WHERE p.""Id"" = ""RoleId""
            AND p.""ScopeType"" = ''platform''
            AND current_setting(''app.platform_scope'', true) = ''true''));';
        EXECUTE 'DROP POLICY IF EXISTS platform_isolation ON access.""ACCESS_PlatformMembers"";';
        EXECUTE 'CREATE POLICY platform_isolation ON access.""ACCESS_PlatformMembers"" FOR ALL USING (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true'') WITH CHECK (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true'');';
        EXECUTE 'DROP POLICY IF EXISTS platform_isolation_platform_select ON access.""ACCESS_PlatformMembers"";';
        EXECUTE 'CREATE POLICY platform_isolation_platform_select ON access.""ACCESS_PlatformMembers"" FOR SELECT USING (current_setting(''app.platform_scope'', true) = ''true'');';
END
$$;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Fail-closed rollback: platform-plane rows return to
            // admin/system-only visibility; tenant/branch legs unchanged.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF to_regclass('store.""STO_Branches""') IS NULL
       OR to_regclass('access.""ACCESS_Roles""') IS NULL THEN
        RETURN;
    END IF;
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation ON access.""ACCESS_Roles"";';
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation_platform_select ON access.""ACCESS_Roles"";';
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
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation_platform_select ON access.""ACCESS_Assignments"";';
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
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation_platform_select ON access.""ACCESS_AuditEntries"";';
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
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation_platform_select ON access.""CacheInvalidations"";';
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
        EXECUTE 'DROP POLICY IF EXISTS scope_isolation_platform_select ON access.""ACCESS_RolePermissions"";';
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
        EXECUTE 'DROP POLICY IF EXISTS platform_isolation ON access.""ACCESS_PlatformMembers"";';
        EXECUTE 'DROP POLICY IF EXISTS platform_isolation_platform_select ON access.""ACCESS_PlatformMembers"";';
        EXECUTE 'CREATE POLICY platform_isolation ON access.""ACCESS_PlatformMembers"" FOR ALL USING (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true'') WITH CHECK (current_setting(''app.is_system'', true) = ''true''
        OR current_setting(''app.is_platform_admin'', true) = ''true'');';
END
$$;
");
        }
    }
}
