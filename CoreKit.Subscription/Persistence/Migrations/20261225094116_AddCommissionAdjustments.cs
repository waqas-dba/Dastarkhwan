using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCommissionAdjustments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SUB_CommissionAdjustments",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: true),
                    AccrualId = table.Column<Guid>(type: "uuid", nullable: true),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    OrderPaymentId = table.Column<Guid>(type: "uuid", nullable: true),
                    IdempotencyKey = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    IdempotencyFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RefundedAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    CumulativeRefundedAfter = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    CumulativeReversedAfter = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    IsShadow = table.Column<bool>(type: "boolean", nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StatementId = table.Column<Guid>(type: "uuid", nullable: true),
                    StatementedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_CommissionAdjustments", x => x.Id);
                    table.UniqueConstraint("AK_SUB_CommissionAdjustments_Tenant_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_SUB_CommissionAdjustments_Amount", "CAST(\"Amount\" AS numeric) >= 0");
                    table.CheckConstraint("CK_SUB_CommissionAdjustments_Kind", "\"Kind\" IN ('RefundReversal', 'ManualCredit', 'ManualDebit')");
                    table.CheckConstraint("CK_SUB_CommissionAdjustments_ManualShape", "\"Kind\" = 'RefundReversal' OR (\"Reason\" IS NOT NULL AND \"IdempotencyKey\" IS NOT NULL AND \"IsShadow\" = false)");
                    table.CheckConstraint("CK_SUB_CommissionAdjustments_RefundAmounts", "(\"RefundedAmount\" IS NULL OR CAST(\"RefundedAmount\" AS numeric) >= 0) AND (\"CumulativeRefundedAfter\" IS NULL OR CAST(\"CumulativeRefundedAfter\" AS numeric) >= 0) AND (\"CumulativeReversedAfter\" IS NULL OR CAST(\"CumulativeReversedAfter\" AS numeric) >= 0)");
                    table.CheckConstraint("CK_SUB_CommissionAdjustments_RefundShape", "(\"Kind\" = 'RefundReversal') = (\"OrderPaymentId\" IS NOT NULL)");
                    table.CheckConstraint("CK_SUB_CommissionAdjustments_ReversalLinks", "\"Kind\" <> 'RefundReversal' OR (\"AccrualId\" IS NOT NULL AND \"BranchId\" IS NOT NULL AND \"OrderId\" IS NOT NULL AND \"RefundedAmount\" IS NOT NULL AND \"CumulativeRefundedAfter\" IS NOT NULL AND \"CumulativeReversedAfter\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_SUB_CommissionAdjustments_SUB_CommissionAccruals_TenantId_A~",
                        columns: x => new { x.TenantId, x.AccrualId },
                        principalSchema: "subscription",
                        principalTable: "SUB_CommissionAccruals",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionAdjustments_AccrualId",
                schema: "subscription",
                table: "SUB_CommissionAdjustments",
                column: "AccrualId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionAdjustments_StatementId",
                schema: "subscription",
                table: "SUB_CommissionAdjustments",
                column: "StatementId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionAdjustments_TenantId_AccrualId",
                schema: "subscription",
                table: "SUB_CommissionAdjustments",
                columns: new[] { "TenantId", "AccrualId" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionAdjustments_TenantId_CreatedAtUtc",
                schema: "subscription",
                table: "SUB_CommissionAdjustments",
                columns: new[] { "TenantId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionAdjustments_UnstatementedLive",
                schema: "subscription",
                table: "SUB_CommissionAdjustments",
                column: "TenantId",
                filter: "\"StatementId\" IS NULL AND \"IsShadow\" = false");

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionAdjustments_OrderPaymentId",
                schema: "subscription",
                table: "SUB_CommissionAdjustments",
                column: "OrderPaymentId",
                unique: true,
                filter: "\"OrderPaymentId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionAdjustments_Tenant_IdempotencyKey",
                schema: "subscription",
                table: "SUB_CommissionAdjustments",
                columns: new[] { "TenantId", "IdempotencyKey" },
                unique: true,
                filter: "\"IdempotencyKey\" IS NOT NULL");

            // RLS (BILL-05, BILL-02 §6.1, module-owns-its-policies):
            // split policies in the same migration that creates the
            // table, mirroring accruals/exceptions — SELECT system
            // OR platform OR own tenant; INSERT/UPDATE/DELETE system
            // OR platform only (reversals write in system scope via
            // hook adapter/sweep, manual adjustments in platform
            // scope; tenants have no commission write path). Service
            // guards remain the primary control; RLS is the database
            // wall under both.
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionAdjustments\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionAdjustments\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY commission_adjustments_select ON subscription."SUB_CommissionAdjustments"
                  FOR SELECT
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
            migrationBuilder.Sql("""
                CREATE POLICY commission_adjustments_insert ON subscription."SUB_CommissionAdjustments"
                  FOR INSERT
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true');
                """);
            migrationBuilder.Sql("""
                CREATE POLICY commission_adjustments_update ON subscription."SUB_CommissionAdjustments"
                  FOR UPDATE
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true')
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true');
                """);
            migrationBuilder.Sql("""
                CREATE POLICY commission_adjustments_delete ON subscription."SUB_CommissionAdjustments"
                  FOR DELETE
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true');
                """);
            // Runtime-role grant (BILL-04 precedent): default
            // privileges cover it when the role script ran first;
            // this guarded grant covers the opposite order.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        GRANT SELECT, INSERT, UPDATE, DELETE
            ON subscription.""SUB_CommissionAdjustments"" TO dastarkhwan_app;
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Defensive down (BILL-02 §12.2): pre-live only. Once
            // any adjustment exists, dropping the table would
            // destroy financial history — refuse and disable/
            // forward-fix instead.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM subscription.""SUB_CommissionAdjustments"") THEN
        RAISE EXCEPTION 'AddCommissionAdjustments down refused: commission financial rows exist (pre-live rollback only)';
    END IF;
END
$$;");
            foreach (var cmd in new[] { "select", "insert", "update", "delete" })
                migrationBuilder.Sql(
                    $"DROP POLICY IF EXISTS commission_adjustments_{cmd} ON subscription.\"SUB_CommissionAdjustments\";");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionAdjustments\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionAdjustments\" DISABLE ROW LEVEL SECURITY;");
            migrationBuilder.DropTable(
                name: "SUB_CommissionAdjustments",
                schema: "subscription");
        }
    }
}
