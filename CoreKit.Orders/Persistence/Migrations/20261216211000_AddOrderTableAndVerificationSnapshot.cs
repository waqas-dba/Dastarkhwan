using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <summary>
    /// Table + dine-in verification snapshots (table ordering,
    /// 2026-12-16): TableNameSnapshot/SectionNameSnapshot on
    /// ORD_Orders (names as sold, rename-proof history),
    /// TableNameSnapshot on ORD_TableSessions (name at open) and
    /// ORD_OrderNotifications (frozen at staging), plus the QR
    /// verification verdict on ORD_Orders — outcome, policy, rounded
    /// accuracy metres, verified-at. NO raw guest coordinates or
    /// distance are stored anywhere. All columns nullable, no
    /// backfill: pre-snapshot rows read null and the DTOs fall back
    /// to the live table name. No new table, so no RLS inventory
    /// change. Owner-applied; idempotent ADD COLUMN IF NOT EXISTS
    /// (the AddStoreLocation precedent) so a manual re-run after a
    /// partial apply is safe.
    /// </summary>
    public partial class AddOrderTableAndVerificationSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" ADD COLUMN IF NOT EXISTS \"TableNameSnapshot\" character varying(160);");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" ADD COLUMN IF NOT EXISTS \"SectionNameSnapshot\" character varying(160);");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" ADD COLUMN IF NOT EXISTS \"DineInVerificationOutcome\" character varying(16);");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" ADD COLUMN IF NOT EXISTS \"DineInVerificationPolicy\" character varying(16);");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" ADD COLUMN IF NOT EXISTS \"DineInAccuracyMeters\" integer;");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" ADD COLUMN IF NOT EXISTS \"DineInVerifiedAtUtc\" timestamp with time zone;");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_TableSessions\" ADD COLUMN IF NOT EXISTS \"TableNameSnapshot\" character varying(160);");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_OrderNotifications\" ADD COLUMN IF NOT EXISTS \"TableNameSnapshot\" character varying(160);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_OrderNotifications\" DROP COLUMN IF EXISTS \"TableNameSnapshot\";");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_TableSessions\" DROP COLUMN IF EXISTS \"TableNameSnapshot\";");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" DROP COLUMN IF EXISTS \"DineInVerifiedAtUtc\";");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" DROP COLUMN IF EXISTS \"DineInAccuracyMeters\";");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" DROP COLUMN IF EXISTS \"DineInVerificationPolicy\";");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" DROP COLUMN IF EXISTS \"DineInVerificationOutcome\";");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" DROP COLUMN IF EXISTS \"SectionNameSnapshot\";");
            migrationBuilder.Sql(
                "ALTER TABLE orders.\"ORD_Orders\" DROP COLUMN IF EXISTS \"TableNameSnapshot\";");
        }
    }
}
