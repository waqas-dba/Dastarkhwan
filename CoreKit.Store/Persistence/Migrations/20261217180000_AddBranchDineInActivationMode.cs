using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <summary>
    /// Branch dine-in activation mode (E-01, 2026-12-17):
    /// ActivationMode on STO_BranchDineInVerifications —
    /// scan_and_order (the DEFAULT: a guest QR scan opens/joins the
    /// table session and orders with no staff action) or
    /// waiter_activation (staff open the table first). Existing rows
    /// backfill to the default through the column default; branches
    /// with no configuration row already read the default in code, so
    /// every printed QR keeps working and no branch needs a reprint
    /// or a settings visit to get scan-and-order. Idempotent SQL
    /// (IF NOT EXISTS / guarded constraint) so a partial apply or a
    /// re-run is safe; owner-applied like every Store migration.
    /// </summary>
    public partial class AddBranchDineInActivationMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // FORCE RLS on STO_BranchDineInVerifications hides existing
            // rows from the repair UPDATE below when the migration
            // connection carries no tenant/system setting — blank or
            // unknown ActivationMode values would survive and the check
            // constraint would then abort. Enter system scope first
            // (20261216210000 precedent). The setting is session-scoped;
            // Npgsql resets pooled connections.
            migrationBuilder.Sql("SET app.is_system = 'true';");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_BranchDineInVerifications\" ADD COLUMN IF NOT EXISTS \"ActivationMode\" character varying(32) NOT NULL DEFAULT 'scan_and_order';");
            // Repair any blank/unknown value a partial earlier run
            // could have left, before the check constraint lands.
            migrationBuilder.Sql(
                "UPDATE store.\"STO_BranchDineInVerifications\" SET \"ActivationMode\" = 'scan_and_order' WHERE \"ActivationMode\" IS NULL OR \"ActivationMode\" NOT IN ('scan_and_order','waiter_activation');");
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint
                   WHERE conname = 'CK_STO_BranchDineInVerifications_ActivationMode') THEN
        ALTER TABLE store.""STO_BranchDineInVerifications""
            ADD CONSTRAINT ""CK_STO_BranchDineInVerifications_ActivationMode""
            CHECK (""ActivationMode"" IN ('scan_and_order','waiter_activation'));
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_BranchDineInVerifications\" DROP CONSTRAINT IF EXISTS \"CK_STO_BranchDineInVerifications_ActivationMode\";");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_BranchDineInVerifications\" DROP COLUMN IF EXISTS \"ActivationMode\";");
        }
    }
}
