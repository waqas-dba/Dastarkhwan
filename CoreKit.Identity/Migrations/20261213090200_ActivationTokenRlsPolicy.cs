using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Migrations
{
    /// <inheritdoc />
    public partial class ActivationTokenRlsPolicy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Phase 2 Lane B (audit HIGH-1 / D-033(d)): the D-154
            // activation-token table shipped tenant-bearing
            // (TenantId NOT NULL) with no RLS policy, so post-activation
            // any app-role session could read/write every tenant's
            // token hashes. Direct-TenantId template: manager
            // issue/reissue/revoke run in tenant request context;
            // anonymous redemption and the retention sweep enter the
            // system scope in code (EmployeeAccountProvisioner.
            // ActivateAsync, IdentityTokenRetentionService), exactly
            // like Identity_PlatformRevokedTokens. The conditional
            // grant is table-scoped (never schema-wide: that would
            // re-grant audit-table UPDATE/DELETE). Down removes the
            // policy and disables RLS on this table only.

            migrationBuilder.Sql(@"
ALTER TABLE identity.""Identity_AccountActivationTokens"" ENABLE ROW LEVEL SECURITY;
ALTER TABLE identity.""Identity_AccountActivationTokens"" FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON identity.""Identity_AccountActivationTokens"";
CREATE POLICY tenant_isolation ON identity.""Identity_AccountActivationTokens""
  FOR ALL
  USING (current_setting('app.is_system', true) = 'true'
    OR current_setting('app.is_platform_admin', true) = 'true'
    OR ""TenantId"" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
  WITH CHECK (current_setting('app.is_system', true) = 'true'
    OR current_setting('app.is_platform_admin', true) = 'true'
    OR ""TenantId"" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON identity.""Identity_AccountActivationTokens"" TO dastarkhwan_app';
    END IF;
END
$$;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DROP POLICY IF EXISTS tenant_isolation ON identity.""Identity_AccountActivationTokens"";
ALTER TABLE identity.""Identity_AccountActivationTokens"" NO FORCE ROW LEVEL SECURITY;
ALTER TABLE identity.""Identity_AccountActivationTokens"" DISABLE ROW LEVEL SECURITY;
");
        }
    }
}
