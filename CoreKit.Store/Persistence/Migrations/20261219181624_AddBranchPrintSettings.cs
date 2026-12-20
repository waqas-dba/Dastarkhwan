using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <summary>
    /// Branch print settings (printer module MVP, 2026-12-19): four
    /// additive columns on STO_Branches — ReceiptPrintingEnabled,
    /// KitchenPrintingEnabled and ShowLogoOnReceipt (boolean NOT NULL
    /// DEFAULT true, so every existing branch wakes up printing
    /// exactly as before the printer module) and ReceiptFooterText
    /// (varchar(120), nullable; null prints the built-in thank-you
    /// line). No new table — STO_Branches is already RLS-policied and
    /// the columns inherit it; no backfill beyond the defaults.
    /// Owner-applied; the SQL is idempotent (IF NOT EXISTS / IF
    /// EXISTS) so a manual re-run after a partial apply is safe,
    /// matching the house migration shape.
    /// </summary>
    public partial class AddBranchPrintSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" ADD COLUMN IF NOT EXISTS \"ReceiptPrintingEnabled\" boolean NOT NULL DEFAULT true;");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" ADD COLUMN IF NOT EXISTS \"KitchenPrintingEnabled\" boolean NOT NULL DEFAULT true;");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" ADD COLUMN IF NOT EXISTS \"ShowLogoOnReceipt\" boolean NOT NULL DEFAULT true;");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" ADD COLUMN IF NOT EXISTS \"ReceiptFooterText\" character varying(120);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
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
    }
}
