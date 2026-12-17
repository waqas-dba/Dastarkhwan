using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <summary>
    /// S-01 (L4-01, the storefront audit's sole P0): the per-order public
    /// access token hash on ORD_Orders. Public status/receipt/cancel/
    /// WhatsApp-link previously authorized on the sequential order
    /// number + the customer's phone — a guessable credential exposing
    /// receipt PII and cancellation. Now public placement mints a
    /// 256-bit CSPRNG token, returns the plaintext once, and stores
    /// ONLY its SHA-256 hex digest here (64 chars, length check
    /// constraint, unique where present). Nullable, no backfill:
    /// pre-S-01 and staff-placed orders carry null and fail closed on
    /// the public plane (no number+phone grace — that pair is the P0);
    /// staff flows are unchanged. No new table, so no RLS inventory
    /// change. Owner-applied via restart; idempotent DDL (the
    /// AddOrderTableAndVerificationSnapshot precedent) so a manual
    /// re-run after a partial apply is safe.
    /// </summary>
    public partial class AddOrderPublicAccessTokenHash : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" ADD COLUMN IF NOT EXISTS \"PublicAccessTokenHash\" character varying(64);");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_ORD_Orders_PublicAccessTokenHash\" " +
                "ON orders.\"ORD_Orders\" (\"PublicAccessTokenHash\") " +
                "WHERE \"PublicAccessTokenHash\" IS NOT NULL;");
            migrationBuilder.Sql(
                "DO $$ BEGIN " +
                "IF NOT EXISTS (SELECT 1 FROM pg_constraint " +
                "WHERE conname = 'CK_ORD_Orders_PublicAccessTokenHashLength') THEN " +
                "ALTER TABLE orders.\"ORD_Orders\" ADD CONSTRAINT \"CK_ORD_Orders_PublicAccessTokenHashLength\" " +
                "CHECK (\"PublicAccessTokenHash\" IS NULL OR length(\"PublicAccessTokenHash\") = 64); " +
                "END IF; END $$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" DROP CONSTRAINT IF EXISTS \"CK_ORD_Orders_PublicAccessTokenHashLength\";");
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS orders.\"IX_ORD_Orders_PublicAccessTokenHash\";");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" DROP COLUMN IF EXISTS \"PublicAccessTokenHash\";");
        }
    }
}
