using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCommissionRatesAndPlanRate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "CommissionRatePercent",
                schema: "subscription",
                table: "SUB_PlanVersions",
                type: "numeric(9,4)",
                precision: 9,
                scale: 4,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SUB_CommissionRates",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: true),
                    RatePercent = table.Column<decimal>(type: "numeric(9,4)", precision: 9, scale: 4, nullable: false),
                    EffectiveFromUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EffectiveToUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CancelledAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_CommissionRates", x => x.Id);
                    table.CheckConstraint("CK_SUB_CommissionRates_Interval", "\"EffectiveToUtc\" IS NULL OR \"EffectiveToUtc\" > \"EffectiveFromUtc\"");
                    table.CheckConstraint("CK_SUB_CommissionRates_RatePercent", "CAST(\"RatePercent\" AS numeric) >= 0 AND CAST(\"RatePercent\" AS numeric) <= 100");
                    table.CheckConstraint("CK_SUB_CommissionRates_Scope", "\"Scope\" IN ('Platform', 'Tenant', 'Branch')");
                    table.CheckConstraint("CK_SUB_CommissionRates_ScopeShape", "(\"Scope\" = 'Platform' AND \"TenantId\" IS NULL AND \"BranchId\" IS NULL) OR (\"Scope\" = 'Tenant' AND \"TenantId\" IS NOT NULL AND \"BranchId\" IS NULL) OR (\"Scope\" = 'Branch' AND \"TenantId\" IS NOT NULL AND \"BranchId\" IS NOT NULL)");
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_SUB_PlanVersions_CommissionRate",
                schema: "subscription",
                table: "SUB_PlanVersions",
                sql: "\"CommissionRatePercent\" IS NULL OR (CAST(\"CommissionRatePercent\" AS numeric) >= 0 AND CAST(\"CommissionRatePercent\" AS numeric) <= 100)");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionRates_Scope_EffectiveFromUtc",
                schema: "subscription",
                table: "SUB_CommissionRates",
                columns: new[] { "Scope", "EffectiveFromUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionRates_TenantId_BranchId_EffectiveFromUtc",
                schema: "subscription",
                table: "SUB_CommissionRates",
                columns: new[] { "TenantId", "BranchId", "EffectiveFromUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionRates_TenantId_EffectiveFromUtc",
                schema: "subscription",
                table: "SUB_CommissionRates",
                columns: new[] { "TenantId", "EffectiveFromUtc" });

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionRates_Branch_Open",
                schema: "subscription",
                table: "SUB_CommissionRates",
                columns: new[] { "TenantId", "BranchId" },
                unique: true,
                filter: "\"Scope\" = 'Branch' AND \"EffectiveToUtc\" IS NULL AND \"CancelledAtUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionRates_Platform_Open",
                schema: "subscription",
                table: "SUB_CommissionRates",
                column: "Scope",
                unique: true,
                filter: "\"Scope\" = 'Platform' AND \"EffectiveToUtc\" IS NULL AND \"CancelledAtUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionRates_Tenant_Open",
                schema: "subscription",
                table: "SUB_CommissionRates",
                column: "TenantId",
                unique: true,
                filter: "\"Scope\" = 'Tenant' AND \"EffectiveToUtc\" IS NULL AND \"CancelledAtUtc\" IS NULL");

            // RLS (BILL-02 §3.1, module-owns-its-policies): split
            // policies in the same migration that creates the table.
            // SELECT: system OR platform OR platform-scope row
            // (TenantId IS NULL — the standard rate is public by
            // design, D8) OR own tenant; another tenant's tenant/branch
            // rates are never readable. INSERT/UPDATE/DELETE: system
            // OR platform only — tenants have no rate write path at
            // any layer. Service guards remain the primary control.
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_CommissionRates\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_CommissionRates\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY commission_rates_select ON subscription."SUB_CommissionRates"
                  FOR SELECT
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" IS NULL
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
            migrationBuilder.Sql("""
                CREATE POLICY commission_rates_insert ON subscription."SUB_CommissionRates"
                  FOR INSERT
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true');
                """);
            migrationBuilder.Sql("""
                CREATE POLICY commission_rates_update ON subscription."SUB_CommissionRates"
                  FOR UPDATE
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true')
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true');
                """);
            migrationBuilder.Sql("""
                CREATE POLICY commission_rates_delete ON subscription."SUB_CommissionRates"
                  FOR DELETE
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true');
                """);
            // Runtime-role grant (MoneyCorrections precedent): default
            // privileges cover it when the role script ran first; this
            // guarded grant covers the opposite order.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON subscription.""SUB_CommissionRates"" TO dastarkhwan_app';
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Defensive down (BILL-02 §12.2): pre-live only. Once any
            // rate is configured, dropping the table/column would
            // destroy financial configuration history — refuse and
            // forward-fix / disable instead.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM subscription.""SUB_CommissionRates"")
       OR EXISTS (SELECT 1 FROM subscription.""SUB_PlanVersions"" WHERE ""CommissionRatePercent"" IS NOT NULL) THEN
        RAISE EXCEPTION 'AddCommissionRatesAndPlanRate down refused: commission rates are configured (pre-live rollback only)';
    END IF;
END
$$;");
            migrationBuilder.Sql("DROP POLICY IF EXISTS commission_rates_select ON subscription.\"SUB_CommissionRates\";");
            migrationBuilder.Sql("DROP POLICY IF EXISTS commission_rates_insert ON subscription.\"SUB_CommissionRates\";");
            migrationBuilder.Sql("DROP POLICY IF EXISTS commission_rates_update ON subscription.\"SUB_CommissionRates\";");
            migrationBuilder.Sql("DROP POLICY IF EXISTS commission_rates_delete ON subscription.\"SUB_CommissionRates\";");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_CommissionRates\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_CommissionRates\" DISABLE ROW LEVEL SECURITY;");
            migrationBuilder.DropTable(
                name: "SUB_CommissionRates",
                schema: "subscription");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SUB_PlanVersions_CommissionRate",
                schema: "subscription",
                table: "SUB_PlanVersions");

            migrationBuilder.DropColumn(
                name: "CommissionRatePercent",
                schema: "subscription",
                table: "SUB_PlanVersions");
        }
    }
}
