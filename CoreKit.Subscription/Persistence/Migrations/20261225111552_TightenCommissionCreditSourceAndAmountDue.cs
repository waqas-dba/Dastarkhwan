using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TightenCommissionCreditSourceAndAmountDue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // BILL-07 tightening (BILL-02 §8.5): commission credit
            // is minted only by a negative statement, so its source
            // is NOT NULL; AmountDueAtIssue is pinned to the
            // issuance-state formula. Preflight refuses — never
            // repairs — financial rows that violate either rule
            // (a null source or an unfinalized due is an operator
            // investigation, not a migration default). No new
            // table: RLS inventory unchanged.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM subscription.""SUB_CommissionCredits""
               WHERE ""SourceStatementId"" IS NULL) THEN
        RAISE EXCEPTION 'TightenCommissionCreditSourceAndAmountDue up refused: commission credit rows without a source statement exist';
    END IF;
    IF EXISTS (SELECT 1 FROM subscription.""SUB_CommissionStatements"" WHERE NOT (
        (""IssuanceState"" = 'NotRequired'
            AND CAST(""CommissionCreditApplied"" AS numeric) = 0
            AND CAST(""OverpaymentCreditApplied"" AS numeric) = 0
            AND CAST(""AmountDueAtIssue"" AS numeric) = 0)
        OR (""IssuanceState"" = 'PendingIssuance'
            AND CAST(""CommissionCreditApplied"" AS numeric) = 0
            AND CAST(""OverpaymentCreditApplied"" AS numeric) = 0
            AND CAST(""AmountDueAtIssue"" AS numeric)
                = CAST(""PreCreditNetAmount"" AS numeric))
        OR (""IssuanceState"" = 'Issued'
            AND CAST(""CommissionCreditApplied"" AS numeric)
                + CAST(""OverpaymentCreditApplied"" AS numeric)
                <= CAST(""PreCreditNetAmount"" AS numeric)
            AND CAST(""AmountDueAtIssue"" AS numeric)
                = CAST(""PreCreditNetAmount"" AS numeric)
                - CAST(""CommissionCreditApplied"" AS numeric)
                - CAST(""OverpaymentCreditApplied"" AS numeric)))) THEN
        RAISE EXCEPTION 'TightenCommissionCreditSourceAndAmountDue up refused: statement AmountDueAtIssue rows violate the issuance formula';
    END IF;
END
$$;");
            migrationBuilder.DropIndex(
                name: "UX_SUB_CommissionCredits_SourceStatementId",
                schema: "subscription",
                table: "SUB_CommissionCredits");

            migrationBuilder.AlterColumn<Guid>(
                name: "SourceStatementId",
                schema: "subscription",
                table: "SUB_CommissionCredits",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_SUB_CommissionStatements_AmountDueAtIssue",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                sql: "(\"IssuanceState\" = 'NotRequired' AND CAST(\"CommissionCreditApplied\" AS numeric) = 0 AND CAST(\"OverpaymentCreditApplied\" AS numeric) = 0 AND CAST(\"AmountDueAtIssue\" AS numeric) = 0) OR (\"IssuanceState\" = 'PendingIssuance' AND CAST(\"CommissionCreditApplied\" AS numeric) = 0 AND CAST(\"OverpaymentCreditApplied\" AS numeric) = 0 AND CAST(\"AmountDueAtIssue\" AS numeric) = CAST(\"PreCreditNetAmount\" AS numeric)) OR (\"IssuanceState\" = 'Issued' AND CAST(\"CommissionCreditApplied\" AS numeric) + CAST(\"OverpaymentCreditApplied\" AS numeric) <= CAST(\"PreCreditNetAmount\" AS numeric) AND CAST(\"AmountDueAtIssue\" AS numeric) = CAST(\"PreCreditNetAmount\" AS numeric) - CAST(\"CommissionCreditApplied\" AS numeric) - CAST(\"OverpaymentCreditApplied\" AS numeric))");

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionCredits_SourceStatementId",
                schema: "subscription",
                table: "SUB_CommissionCredits",
                column: "SourceStatementId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Defensive down (BILL-02 §12.2): pre-live only. Once
            // statement/credit rows exist, loosening would permit
            // unattributed commission credit and unfinalized
            // amounts due over live financial history — refuse and
            // forward-fix instead.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM subscription.""SUB_CommissionStatements"")
       OR EXISTS (SELECT 1 FROM subscription.""SUB_CommissionCredits"") THEN
        RAISE EXCEPTION 'TightenCommissionCreditSourceAndAmountDue down refused: commission financial rows exist (pre-live rollback only)';
    END IF;
END
$$;");
            migrationBuilder.DropCheckConstraint(
                name: "CK_SUB_CommissionStatements_AmountDueAtIssue",
                schema: "subscription",
                table: "SUB_CommissionStatements");

            migrationBuilder.DropIndex(
                name: "UX_SUB_CommissionCredits_SourceStatementId",
                schema: "subscription",
                table: "SUB_CommissionCredits");

            migrationBuilder.AlterColumn<Guid>(
                name: "SourceStatementId",
                schema: "subscription",
                table: "SUB_CommissionCredits",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionCredits_SourceStatementId",
                schema: "subscription",
                table: "SUB_CommissionCredits",
                column: "SourceStatementId",
                unique: true,
                filter: "\"SourceStatementId\" IS NOT NULL");
        }
    }
}
