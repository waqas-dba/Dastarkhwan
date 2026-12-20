using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <summary>
    /// D-173 Printing extraction: the four branch print-policy columns
    /// (D-172) leave STO_Branches — CoreKit.Printing owns the policy
    /// now (printing.PRN_BranchPrintSettings). APPLY ORDER IS
    /// LOAD-BEARING: the Printing Initial migration (which backfills
    /// non-default values from these columns) must run BEFORE this
    /// one, or configured values are lost. Development startup and
    /// the scratch-database harness already order Printing before
    /// Store; a manual deployment must do the same. DROP COLUMN IF
    /// EXISTS keeps every state clean: a database where
    /// 20261219181624_AddBranchPrintSettings was never applied has no
    /// columns to drop, and a re-run after a partial apply is safe.
    /// Owner-applied, like its predecessor.
    /// </summary>
    public partial class RemoveBranchPrintSettingsColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" DROP COLUMN IF EXISTS \"ReceiptFooterText\";");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" DROP COLUMN IF EXISTS \"ShowLogoOnReceipt\";");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" DROP COLUMN IF EXISTS \"KitchenPrintingEnabled\";");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" DROP COLUMN IF EXISTS \"ReceiptPrintingEnabled\";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Restores the D-172 columns with their defaults. Values
            // configured in Printing are NOT copied back — a rollback
            // past the extraction restores shape, not policy (the
            // Printing table keeps the truth until it too is dropped).
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" ADD COLUMN IF NOT EXISTS \"ReceiptPrintingEnabled\" boolean NOT NULL DEFAULT true;");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" ADD COLUMN IF NOT EXISTS \"KitchenPrintingEnabled\" boolean NOT NULL DEFAULT true;");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" ADD COLUMN IF NOT EXISTS \"ShowLogoOnReceipt\" boolean NOT NULL DEFAULT true;");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" ADD COLUMN IF NOT EXISTS \"ReceiptFooterText\" character varying(120);");
        }
    }
}
