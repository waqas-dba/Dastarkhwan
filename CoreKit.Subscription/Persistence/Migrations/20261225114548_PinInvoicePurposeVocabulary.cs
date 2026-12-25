using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PinInvoicePurposeVocabulary : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // BILL-08 P1-3: pin the invoice purpose vocabulary
            // (InvoicePurposes: Initial | Renewal | PlanChange |
            // Commission) in the database. Preflight refuses —
            // never repairs — rows outside the vocabulary: an
            // unknown purpose is an operator investigation (which
            // money kind is this bill?), not a value a migration
            // may silently reclassify. Code predicates already
            // fail closed on such rows (subscription-purpose set
            // membership); this constraint stops new ones. No new
            // table: RLS inventory unchanged.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM subscription.""SUB_Invoices""
               WHERE ""Purpose"" NOT IN
                   ('Initial', 'Renewal', 'PlanChange', 'Commission')) THEN
        RAISE EXCEPTION 'PinInvoicePurposeVocabulary up refused: invoices with a purpose outside Initial/Renewal/PlanChange/Commission exist';
    END IF;
END
$$;");
            migrationBuilder.AddCheckConstraint(
                name: "CK_SUB_Invoices_Purpose",
                schema: "subscription",
                table: "SUB_Invoices",
                sql: "\"Purpose\" IN ('Initial', 'Renewal', 'PlanChange', 'Commission')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Defensive down (BILL-02 §12.2 precedent): pre-live
            // only. Once commission invoices exist, loosening
            // would permit unknown-purpose bills over live
            // commission history — refuse and forward-fix instead.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM subscription.""SUB_Invoices""
               WHERE ""Purpose"" = 'Commission') THEN
        RAISE EXCEPTION 'PinInvoicePurposeVocabulary down refused: commission invoices exist (pre-live rollback only)';
    END IF;
END
$$;");
            migrationBuilder.DropCheckConstraint(
                name: "CK_SUB_Invoices_Purpose",
                schema: "subscription",
                table: "SUB_Invoices");
        }
    }
}
