using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCommissionStatementsAndCredits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "IdempotencyFingerprint",
                schema: "subscription",
                table: "SUB_MoneyCorrections",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IdempotencyKey",
                schema: "subscription",
                table: "SUB_MoneyCorrections",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CommissionStatementId",
                schema: "subscription",
                table: "SUB_InvoiceLines",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LineKind",
                schema: "subscription",
                table: "SUB_InvoiceLines",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Subscription");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_SUB_MoneyCorrections_Tenant_Id",
                schema: "subscription",
                table: "SUB_MoneyCorrections",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateTable(
                name: "SUB_CommissionRefundDrives",
                schema: "subscription",
                columns: table => new
                {
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_CommissionRefundDrives", x => x.OrderId);
                });

            migrationBuilder.CreateTable(
                name: "SUB_CommissionStatements",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    SubscriptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    SourceEnablementId = table.Column<Guid>(type: "uuid", nullable: true),
                    OperationKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    PeriodStartUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PeriodEndUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    GrossCommission = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    ReversalTotal = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    ManualAdjustmentNet = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    PreCreditNetAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    CommissionCreditApplied = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    OverpaymentCreditApplied = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    CreditEarned = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    AmountDueAtIssue = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    AccrualCount = table.Column<int>(type: "integer", nullable: false),
                    AdjustmentCount = table.Column<int>(type: "integer", nullable: false),
                    OpenExceptionCountAtIssue = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    IssuanceState = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    InvoiceId = table.Column<Guid>(type: "uuid", nullable: true),
                    DueAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    IssuedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_CommissionStatements", x => x.Id);
                    table.UniqueConstraint("AK_SUB_CommissionStatements_Tenant_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_SUB_CommissionStatements_Amounts", "CAST(\"GrossCommission\" AS numeric) >= 0 AND CAST(\"ReversalTotal\" AS numeric) >= 0 AND CAST(\"CommissionCreditApplied\" AS numeric) >= 0 AND CAST(\"OverpaymentCreditApplied\" AS numeric) >= 0 AND CAST(\"CreditEarned\" AS numeric) >= 0 AND CAST(\"AmountDueAtIssue\" AS numeric) >= 0 AND \"AccrualCount\" >= 0 AND \"AdjustmentCount\" >= 0 AND \"OpenExceptionCountAtIssue\" >= 0");
                    table.CheckConstraint("CK_SUB_CommissionStatements_CreditEarned", "(CAST(\"PreCreditNetAmount\" AS numeric) < 0 AND CAST(\"CreditEarned\" AS numeric) = -CAST(\"PreCreditNetAmount\" AS numeric)) OR (CAST(\"PreCreditNetAmount\" AS numeric) >= 0 AND CAST(\"CreditEarned\" AS numeric) = 0)");
                    table.CheckConstraint("CK_SUB_CommissionStatements_InvoiceShape", "(\"IssuanceState\" = 'Issued') = (\"InvoiceId\" IS NOT NULL)");
                    table.CheckConstraint("CK_SUB_CommissionStatements_IssuanceShape", "(CAST(\"PreCreditNetAmount\" AS numeric) > 0 AND \"IssuanceState\" IN ('PendingIssuance', 'Issued')) OR (CAST(\"PreCreditNetAmount\" AS numeric) <= 0 AND \"IssuanceState\" = 'NotRequired' AND \"InvoiceId\" IS NULL AND \"DueAtUtc\" IS NULL)");
                    table.CheckConstraint("CK_SUB_CommissionStatements_IssuanceState", "\"IssuanceState\" IN ('NotRequired', 'PendingIssuance', 'Issued')");
                    table.CheckConstraint("CK_SUB_CommissionStatements_Kind", "\"Kind\" IN ('Canonical', 'Final', 'SupplementalFinal')");
                    table.CheckConstraint("CK_SUB_CommissionStatements_Period", "\"PeriodEndUtc\" > \"PeriodStartUtc\"");
                    table.CheckConstraint("CK_SUB_CommissionStatements_SourceShape", "(\"Kind\" = 'Canonical') = (\"SourceEnablementId\" IS NULL)");
                    table.CheckConstraint("CK_SUB_CommissionStatements_Status", "\"Status\" = 'Issued'");
                    table.CheckConstraint("CK_SUB_CommissionStatements_TotalsFoot", "CAST(\"PreCreditNetAmount\" AS numeric) = CAST(\"GrossCommission\" AS numeric) - CAST(\"ReversalTotal\" AS numeric) + CAST(\"ManualAdjustmentNet\" AS numeric)");
                    table.ForeignKey(
                        name: "FK_SUB_CommissionStatements_SUB_CommissionEnablements_TenantId~",
                        columns: x => new { x.TenantId, x.SourceEnablementId },
                        principalSchema: "subscription",
                        principalTable: "SUB_CommissionEnablements",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SUB_CommissionStatements_SUB_Invoices_TenantId_InvoiceId",
                        columns: x => new { x.TenantId, x.InvoiceId },
                        principalSchema: "subscription",
                        principalTable: "SUB_Invoices",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SUB_CommissionStatements_SUB_Subscriptions_TenantId_Subscri~",
                        columns: x => new { x.TenantId, x.SubscriptionId },
                        principalSchema: "subscription",
                        principalTable: "SUB_Subscriptions",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SUB_CommissionTenantStates",
                schema: "subscription",
                columns: table => new
                {
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    LastStatementPeriodEndUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SlicePatternAnchorUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SlicePatternCycle = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_CommissionTenantStates", x => x.TenantId);
                    table.CheckConstraint("CK_SUB_CommissionTenantStates_Cycle", "\"SlicePatternCycle\" IS NULL OR \"SlicePatternCycle\" IN ('Monthly', 'Annual')");
                });

            migrationBuilder.CreateTable(
                name: "SUB_CommissionCredits",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    SourceKind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    SourceStatementId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_CommissionCredits", x => x.Id);
                    table.UniqueConstraint("AK_SUB_CommissionCredits_Tenant_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_SUB_CommissionCredits_Amount", "CAST(\"Amount\" AS numeric) > 0");
                    table.CheckConstraint("CK_SUB_CommissionCredits_SourceKind", "\"SourceKind\" = 'NegativeStatement'");
                    table.ForeignKey(
                        name: "FK_SUB_CommissionCredits_SUB_CommissionStatements_TenantId_Sou~",
                        columns: x => new { x.TenantId, x.SourceStatementId },
                        principalSchema: "subscription",
                        principalTable: "SUB_CommissionStatements",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SUB_CommissionCreditApplications",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreditId = table.Column<Guid>(type: "uuid", nullable: false),
                    StatementId = table.Column<Guid>(type: "uuid", nullable: true),
                    InvoiceId = table.Column<Guid>(type: "uuid", nullable: true),
                    MoneyCorrectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_CommissionCreditApplications", x => x.Id);
                    table.UniqueConstraint("AK_SUB_CommissionCreditApplications_Tenant_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_SUB_CommissionCreditApplications_Amount", "CAST(\"Amount\" AS numeric) > 0");
                    table.CheckConstraint("CK_SUB_CommissionCreditApplications_Shape", "((\"StatementId\" IS NOT NULL AND \"InvoiceId\" IS NOT NULL AND \"MoneyCorrectionId\" IS NULL) OR (\"StatementId\" IS NULL AND \"InvoiceId\" IS NULL AND \"MoneyCorrectionId\" IS NOT NULL))");
                    table.ForeignKey(
                        name: "FK_SUB_CommissionCreditApplications_SUB_CommissionCredits_Tena~",
                        columns: x => new { x.TenantId, x.CreditId },
                        principalSchema: "subscription",
                        principalTable: "SUB_CommissionCredits",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SUB_CommissionCreditApplications_SUB_CommissionStatements_T~",
                        columns: x => new { x.TenantId, x.StatementId },
                        principalSchema: "subscription",
                        principalTable: "SUB_CommissionStatements",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SUB_CommissionCreditApplications_SUB_Invoices_TenantId_Invo~",
                        columns: x => new { x.TenantId, x.InvoiceId },
                        principalSchema: "subscription",
                        principalTable: "SUB_Invoices",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SUB_CommissionCreditApplications_SUB_MoneyCorrections_Tenan~",
                        columns: x => new { x.TenantId, x.MoneyCorrectionId },
                        principalSchema: "subscription",
                        principalTable: "SUB_MoneyCorrections",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_SUB_MoneyCorrections_Tenant_IdempotencyKey",
                schema: "subscription",
                table: "SUB_MoneyCorrections",
                columns: new[] { "TenantId", "IdempotencyKey" },
                unique: true,
                filter: "\"IdempotencyKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_InvoiceLines_CommissionStatementId",
                schema: "subscription",
                table: "SUB_InvoiceLines",
                column: "CommissionStatementId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SUB_InvoiceLines_CommissionShape",
                schema: "subscription",
                table: "SUB_InvoiceLines",
                sql: "(\"LineKind\" = 'Commission') = (\"CommissionStatementId\" IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SUB_InvoiceLines_LineKind",
                schema: "subscription",
                table: "SUB_InvoiceLines",
                sql: "\"LineKind\" IN ('Subscription', 'Commission')");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionAdjustments_TenantId_StatementId",
                schema: "subscription",
                table: "SUB_CommissionAdjustments",
                columns: new[] { "TenantId", "StatementId" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionAccruals_TenantId_StatementId",
                schema: "subscription",
                table: "SUB_CommissionAccruals",
                columns: new[] { "TenantId", "StatementId" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionCreditApplications_CreditId",
                schema: "subscription",
                table: "SUB_CommissionCreditApplications",
                column: "CreditId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionCreditApplications_TenantId_CreditId",
                schema: "subscription",
                table: "SUB_CommissionCreditApplications",
                columns: new[] { "TenantId", "CreditId" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionCreditApplications_TenantId_InvoiceId",
                schema: "subscription",
                table: "SUB_CommissionCreditApplications",
                columns: new[] { "TenantId", "InvoiceId" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionCreditApplications_TenantId_MoneyCorrectionId",
                schema: "subscription",
                table: "SUB_CommissionCreditApplications",
                columns: new[] { "TenantId", "MoneyCorrectionId" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionCreditApplications_TenantId_StatementId",
                schema: "subscription",
                table: "SUB_CommissionCreditApplications",
                columns: new[] { "TenantId", "StatementId" });

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionCreditApplications_ConversionCredit",
                schema: "subscription",
                table: "SUB_CommissionCreditApplications",
                columns: new[] { "MoneyCorrectionId", "CreditId" },
                unique: true,
                filter: "\"MoneyCorrectionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionCreditApplications_StatementCredit",
                schema: "subscription",
                table: "SUB_CommissionCreditApplications",
                columns: new[] { "TenantId", "StatementId", "CreditId" },
                unique: true,
                filter: "\"StatementId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionCredits_TenantId_Currency_CreatedAtUtc",
                schema: "subscription",
                table: "SUB_CommissionCredits",
                columns: new[] { "TenantId", "Currency", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionCredits_TenantId_SourceStatementId",
                schema: "subscription",
                table: "SUB_CommissionCredits",
                columns: new[] { "TenantId", "SourceStatementId" });

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionCredits_SourceStatementId",
                schema: "subscription",
                table: "SUB_CommissionCredits",
                column: "SourceStatementId",
                unique: true,
                filter: "\"SourceStatementId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionRefundDrives_CreatedAtUtc_OrderId",
                schema: "subscription",
                table: "SUB_CommissionRefundDrives",
                columns: new[] { "CreatedAtUtc", "OrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionRefundDrives_TenantId_CreatedAtUtc",
                schema: "subscription",
                table: "SUB_CommissionRefundDrives",
                columns: new[] { "TenantId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionStatements_TenantId_InvoiceId",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                columns: new[] { "TenantId", "InvoiceId" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionStatements_TenantId_PeriodEndUtc",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                columns: new[] { "TenantId", "PeriodEndUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionStatements_TenantId_SourceEnablementId",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                columns: new[] { "TenantId", "SourceEnablementId" });

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionStatements_FinalPerInterval",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                column: "SourceEnablementId",
                unique: true,
                filter: "\"Kind\" = 'Final' AND \"SourceEnablementId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionStatements_InvoiceId",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                column: "InvoiceId",
                unique: true,
                filter: "\"InvoiceId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionStatements_OperationKey",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                column: "OperationKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionStatements_Tenant_Period",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                columns: new[] { "TenantId", "SubscriptionId", "PeriodStartUtc", "PeriodEndUtc" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_SUB_CommissionAccruals_SUB_CommissionStatements_TenantId_St~",
                schema: "subscription",
                table: "SUB_CommissionAccruals",
                columns: new[] { "TenantId", "StatementId" },
                principalSchema: "subscription",
                principalTable: "SUB_CommissionStatements",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_SUB_CommissionAdjustments_SUB_CommissionStatements_TenantId~",
                schema: "subscription",
                table: "SUB_CommissionAdjustments",
                columns: new[] { "TenantId", "StatementId" },
                principalSchema: "subscription",
                principalTable: "SUB_CommissionStatements",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_SUB_InvoiceLines_SUB_CommissionStatements_CommissionStateme~",
                schema: "subscription",
                table: "SUB_InvoiceLines",
                column: "CommissionStatementId",
                principalSchema: "subscription",
                principalTable: "SUB_CommissionStatements",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
            // RLS (BILL-06, BILL-02 §7.4/§8.5, module-owns-its-
            // policies): split policies in the same migration that
            // creates the tables, mirroring accruals/adjustments —
            // SELECT system OR platform OR own tenant; INSERT/
            // UPDATE/DELETE system OR platform only (statement
            // generation runs system/platform, tenants have no
            // commission write path). Refund-drive markers are
            // system-only operational state (sync-state precedent).
            // Service guards remain the primary control; RLS is
            // the database wall under both. Policied-table
            // inventory 96 -> 101.
            foreach (var (table, prefix) in new[]
                     {
                         ("SUB_CommissionStatements", "commission_statements"),
                         ("SUB_CommissionTenantStates", "commission_tenant_states"),
                         ("SUB_CommissionCredits", "commission_credits"),
                         ("SUB_CommissionCreditApplications", "commission_credit_applications"),
                     })
            {
                migrationBuilder.Sql(
                    $"ALTER TABLE subscription.\"{table}\" ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"ALTER TABLE subscription.\"{table}\" FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"""
                    CREATE POLICY {prefix}_select ON subscription."{table}"
                      FOR SELECT
                      USING (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true'
                    OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                    """);
                migrationBuilder.Sql($"""
                    CREATE POLICY {prefix}_insert ON subscription."{table}"
                      FOR INSERT
                      WITH CHECK (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true');
                    """);
                migrationBuilder.Sql($"""
                    CREATE POLICY {prefix}_update ON subscription."{table}"
                      FOR UPDATE
                      USING (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true')
                      WITH CHECK (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true');
                    """);
                migrationBuilder.Sql($"""
                    CREATE POLICY {prefix}_delete ON subscription."{table}"
                      FOR DELETE
                      USING (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true');
                    """);
            }
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionRefundDrives\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionRefundDrives\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY commission_refund_drives_system ON subscription."SUB_CommissionRefundDrives"
                  FOR ALL
                  USING (current_setting('app.is_system', true) = 'true')
                  WITH CHECK (current_setting('app.is_system', true) = 'true');
                """);
            migrationBuilder.Sql(@"
DO $$
DECLARE
    t text;
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        FOREACH t IN ARRAY ARRAY['SUB_CommissionStatements', 'SUB_CommissionTenantStates',
                                 'SUB_CommissionCredits', 'SUB_CommissionCreditApplications',
                                 'SUB_CommissionRefundDrives']
        LOOP
            EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON subscription.%I TO dastarkhwan_app', t);
        END LOOP;
    END IF;
END
$$;");
            // Durable re-drive backfill (BILL-06, BILL-05 P1
            // residual): every accrual that already stands gets
            // a pending refund-drive marker, so a reversal lost
            // by a transient drive throw before this migration
            // (outside refund-stream reach) is re-driven by the
            // sweep rotation / pre-statement drain. Exactly-once
            // stays UNIQUE(OrderPaymentId); decided drives delete
            // their marker. This is completeness repair of an
            // operational obligation, not commission backfill:
            // no accrual, adjustment or statement is created.
            migrationBuilder.Sql(@"
INSERT INTO subscription.""SUB_CommissionRefundDrives""
    (""OrderId"", ""TenantId"", ""CreatedAtUtc"", ""UpdatedAtUtc"", ""AttemptCount"", ""LastError"")
SELECT ""OrderId"", ""TenantId"", ""AccruedAtUtc"", ""AccruedAtUtc"", 0, NULL
FROM subscription.""SUB_CommissionAccruals""
ON CONFLICT (""OrderId"") DO NOTHING;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Defensive down (BILL-02 §12.2): pre-live only. Once
            // any statement/credit/application exists, an accrual
            // or adjustment is claimed, a commission invoice line
            // exists, or a conversion idempotency key is recorded,
            // dropping these tables/columns would destroy
            // financial history — refuse and disable/forward-fix
            // instead. Tenant states and refund-drive markers
            // alone are operational state and do not block.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM subscription.""SUB_CommissionStatements"")
       OR EXISTS (SELECT 1 FROM subscription.""SUB_CommissionCredits"")
       OR EXISTS (SELECT 1 FROM subscription.""SUB_CommissionCreditApplications"")
       OR EXISTS (SELECT 1 FROM subscription.""SUB_CommissionAccruals"" WHERE ""StatementId"" IS NOT NULL)
       OR EXISTS (SELECT 1 FROM subscription.""SUB_CommissionAdjustments"" WHERE ""StatementId"" IS NOT NULL)
       OR EXISTS (SELECT 1 FROM subscription.""SUB_InvoiceLines"" WHERE ""CommissionStatementId"" IS NOT NULL)
       OR EXISTS (SELECT 1 FROM subscription.""SUB_MoneyCorrections"" WHERE ""IdempotencyKey"" IS NOT NULL) THEN
        RAISE EXCEPTION 'AddCommissionStatementsAndCredits down refused: commission financial rows exist (pre-live rollback only)';
    END IF;
END
$$;");
            foreach (var (table, prefix) in new[]
                     {
                         ("SUB_CommissionStatements", "commission_statements"),
                         ("SUB_CommissionTenantStates", "commission_tenant_states"),
                         ("SUB_CommissionCredits", "commission_credits"),
                         ("SUB_CommissionCreditApplications", "commission_credit_applications"),
                     })
            {
                foreach (var cmd in new[] { "select", "insert", "update", "delete" })
                    migrationBuilder.Sql(
                        $"DROP POLICY IF EXISTS {prefix}_{cmd} ON subscription.\"{table}\";");
                migrationBuilder.Sql(
                    $"ALTER TABLE subscription.\"{table}\" NO FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"ALTER TABLE subscription.\"{table}\" DISABLE ROW LEVEL SECURITY;");
            }
            migrationBuilder.Sql(
                "DROP POLICY IF EXISTS commission_refund_drives_system ON subscription.\"SUB_CommissionRefundDrives\";");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionRefundDrives\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionRefundDrives\" DISABLE ROW LEVEL SECURITY;");
            migrationBuilder.DropForeignKey(
                name: "FK_SUB_CommissionAccruals_SUB_CommissionStatements_TenantId_St~",
                schema: "subscription",
                table: "SUB_CommissionAccruals");

            migrationBuilder.DropForeignKey(
                name: "FK_SUB_CommissionAdjustments_SUB_CommissionStatements_TenantId~",
                schema: "subscription",
                table: "SUB_CommissionAdjustments");

            migrationBuilder.DropForeignKey(
                name: "FK_SUB_InvoiceLines_SUB_CommissionStatements_CommissionStateme~",
                schema: "subscription",
                table: "SUB_InvoiceLines");

            migrationBuilder.DropTable(
                name: "SUB_CommissionCreditApplications",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_CommissionRefundDrives",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_CommissionTenantStates",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_CommissionCredits",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_CommissionStatements",
                schema: "subscription");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_SUB_MoneyCorrections_Tenant_Id",
                schema: "subscription",
                table: "SUB_MoneyCorrections");

            migrationBuilder.DropIndex(
                name: "UX_SUB_MoneyCorrections_Tenant_IdempotencyKey",
                schema: "subscription",
                table: "SUB_MoneyCorrections");

            migrationBuilder.DropIndex(
                name: "IX_SUB_InvoiceLines_CommissionStatementId",
                schema: "subscription",
                table: "SUB_InvoiceLines");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SUB_InvoiceLines_CommissionShape",
                schema: "subscription",
                table: "SUB_InvoiceLines");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SUB_InvoiceLines_LineKind",
                schema: "subscription",
                table: "SUB_InvoiceLines");

            migrationBuilder.DropIndex(
                name: "IX_SUB_CommissionAdjustments_TenantId_StatementId",
                schema: "subscription",
                table: "SUB_CommissionAdjustments");

            migrationBuilder.DropIndex(
                name: "IX_SUB_CommissionAccruals_TenantId_StatementId",
                schema: "subscription",
                table: "SUB_CommissionAccruals");

            migrationBuilder.DropColumn(
                name: "IdempotencyFingerprint",
                schema: "subscription",
                table: "SUB_MoneyCorrections");

            migrationBuilder.DropColumn(
                name: "IdempotencyKey",
                schema: "subscription",
                table: "SUB_MoneyCorrections");

            migrationBuilder.DropColumn(
                name: "CommissionStatementId",
                schema: "subscription",
                table: "SUB_InvoiceLines");

            migrationBuilder.DropColumn(
                name: "LineKind",
                schema: "subscription",
                table: "SUB_InvoiceLines");
        }
    }
}
