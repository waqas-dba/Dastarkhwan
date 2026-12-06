using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRowLevelSecurityPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // RLS go-live gate (D-033): policies for the subscription schema, plan
            // docs/RLS-IMPLEMENTATION-PLAN.md §2.3/§3 — tenant-keyed tables use
            // template (a) (SUB_AuditLogs' TenantId is nullable: tenant-less platform
            // rows match only the system/platform branches, per the plan's NULL
            // note); SUB_Overrides and SUB_InvoiceLines are class (b) children via
            // their parents (template (c)). The global catalog tables (SUB_Plans,
            // SUB_PlanVersions, SUB_Features, SUB_PlanEntitlements,
            // SUB_PaymentInstructions) are class (c) and get no policy. Policies are
            // not EF-modeled, so the model snapshot does not change. Down drops each
            // policy, clears FORCE and disables RLS.

            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_Subscriptions\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_Subscriptions\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON subscription.\"SUB_Subscriptions\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_Invoices\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_Invoices\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON subscription.\"SUB_Invoices\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_ManualPayments\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_ManualPayments\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON subscription.\"SUB_ManualPayments\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_TenantAlerts\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_TenantAlerts\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON subscription.\"SUB_TenantAlerts\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_AuditLogs\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_AuditLogs\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON subscription.\"SUB_AuditLogs\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_Overrides\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_Overrides\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON subscription.\"SUB_Overrides\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM subscription.\"SUB_Subscriptions\" p\n" +
                "      WHERE p.\"Id\" = \"SubscriptionId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM subscription.\"SUB_Subscriptions\" p\n" +
                "      WHERE p.\"Id\" = \"SubscriptionId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_InvoiceLines\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_InvoiceLines\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON subscription.\"SUB_InvoiceLines\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM subscription.\"SUB_Invoices\" p\n" +
                "      WHERE p.\"Id\" = \"InvoiceId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM subscription.\"SUB_Invoices\" p\n" +
                "      WHERE p.\"Id\" = \"InvoiceId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON subscription.\"SUB_InvoiceLines\";");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_InvoiceLines\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_InvoiceLines\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON subscription.\"SUB_Overrides\";");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_Overrides\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_Overrides\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON subscription.\"SUB_AuditLogs\";");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_AuditLogs\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_AuditLogs\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON subscription.\"SUB_TenantAlerts\";");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_TenantAlerts\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_TenantAlerts\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON subscription.\"SUB_ManualPayments\";");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_ManualPayments\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_ManualPayments\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON subscription.\"SUB_Invoices\";");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_Invoices\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_Invoices\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON subscription.\"SUB_Subscriptions\";");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_Subscriptions\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_Subscriptions\" DISABLE ROW LEVEL SECURITY;");
        }
    }
}
