using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Delivery.Persistence.Migrations
{
    /// <summary>
    /// Review R3 (M-5): tenant purge vs append-only grants. History and
    /// assignment-history were UPDATE/DELETE-revoked from dastarkhwan_app,
    /// so PurgeTenantDataAsync (ExecuteDeleteAsync as the app role) would
    /// fail post-RLS-activation. The design now matches Payments: history
    /// stays append-only for tenant/platform contexts (split policies —
    /// SELECT/INSERT tenant|system|platform, UPDATE system-only), DELETE
    /// is granted but gated by a system-scope-only RLS policy, so purge
    /// (which enters system scope) works and no tenant context can delete
    /// history. Audit logs stay fully retained (no DELETE grant/policy).
    /// Data-only/grant migration; no model change.
    /// </summary>
    public partial class AuditRound3DeliveryPurgeGrants : Migration
    {
        private static readonly string[] HistoryTables =
            { "DEL_DeliveryHistory", "DEL_DeliveryAssignmentHistory" };

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var table in HistoryTables)
            {
                migrationBuilder.Sql(
                    $"DROP POLICY IF EXISTS tenant_isolation ON delivery.\"{table}\";");
                migrationBuilder.Sql(
                    $"CREATE POLICY tenant_isolation ON delivery.\"{table}\"\n" +
                    "  FOR SELECT\n" +
                    "  USING (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                    "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
                migrationBuilder.Sql(
                    $"CREATE POLICY tenant_insert ON delivery.\"{table}\"\n" +
                    "  FOR INSERT\n" +
                    "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                    "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
                migrationBuilder.Sql(
                    $"CREATE POLICY system_update ON delivery.\"{table}\"\n" +
                    "  FOR UPDATE\n" +
                    "  USING (current_setting('app.is_system', true) = 'true')\n" +
                    "  WITH CHECK (current_setting('app.is_system', true) = 'true');");
                migrationBuilder.Sql(
                    $"CREATE POLICY system_delete ON delivery.\"{table}\"\n" +
                    "  FOR DELETE\n" +
                    "  USING (current_setting('app.is_system', true) = 'true');");
            }
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT DELETE ON delivery.""DEL_DeliveryHistory"" TO dastarkhwan_app';
        EXECUTE 'GRANT DELETE ON delivery.""DEL_DeliveryAssignmentHistory"" TO dastarkhwan_app';
        EXECUTE 'REVOKE UPDATE ON delivery.""DEL_DeliveryHistory"" FROM dastarkhwan_app';
        EXECUTE 'REVOKE UPDATE ON delivery.""DEL_DeliveryAssignmentHistory"" FROM dastarkhwan_app';
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var table in HistoryTables)
            {
                migrationBuilder.Sql(
                    $"DROP POLICY IF EXISTS system_delete ON delivery.\"{table}\";");
                migrationBuilder.Sql(
                    $"DROP POLICY IF EXISTS system_update ON delivery.\"{table}\";");
                migrationBuilder.Sql(
                    $"DROP POLICY IF EXISTS tenant_insert ON delivery.\"{table}\";");
                migrationBuilder.Sql(
                    $"DROP POLICY IF EXISTS tenant_isolation ON delivery.\"{table}\";");
                migrationBuilder.Sql(
                    $"CREATE POLICY tenant_isolation ON delivery.\"{table}\"\n" +
                    "  FOR ALL\n" +
                    "  USING (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                    "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                    "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                    "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            }
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'REVOKE UPDATE, DELETE ON delivery.""DEL_DeliveryHistory"" FROM dastarkhwan_app';
        EXECUTE 'REVOKE UPDATE, DELETE ON delivery.""DEL_DeliveryAssignmentHistory"" FROM dastarkhwan_app';
    END IF;
END
$$;");
        }
    }
}
