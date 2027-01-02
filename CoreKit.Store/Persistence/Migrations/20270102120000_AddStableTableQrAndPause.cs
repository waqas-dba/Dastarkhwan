using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <summary>
    /// Stable table QR + table ordering pause (2027-01-02):
    /// STO_BranchTables.OrderingPaused boolean NOT NULL DEFAULT false
    /// (existing tables are not paused) and
    /// STO_BranchTableQrs.QrVersion integer NULL (null = legacy random
    /// card, still validates, cannot be reprinted; set = stable
    /// reprintable card at that version). No backfill, no new table —
    /// both tables already carry their RLS policies, which cover the
    /// new columns unchanged (policied-table count unchanged).
    /// Owner-applied; Down drops both columns (pause state and stable
    /// versions are lost; printed stable cards then read as legacy).
    /// </summary>
    public partial class AddStableTableQrAndPause : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "OrderingPaused",
                schema: "store",
                table: "STO_BranchTables",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "QrVersion",
                schema: "store",
                table: "STO_BranchTableQrs",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OrderingPaused",
                schema: "store",
                table: "STO_BranchTables");

            migrationBuilder.DropColumn(
                name: "QrVersion",
                schema: "store",
                table: "STO_BranchTableQrs");
        }
    }
}
