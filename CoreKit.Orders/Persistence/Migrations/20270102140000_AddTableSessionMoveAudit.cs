using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <summary>
    /// Move bill (2027-01-02): ORD_TableSessions gains the last-move
    /// audit columns (from-table id/name, instant, actor — the
    /// waiter-assignment audit pattern). All nullable: a session that
    /// never moved reads null, never an invented move. No new table,
    /// so no RLS policy or policied-table count change.
    /// Down drops the four columns.
    /// </summary>
    public partial class AddTableSessionMoveAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "LastMovedFromTableId",
                schema: "orders",
                table: "ORD_TableSessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastMovedFromTableName",
                schema: "orders",
                table: "ORD_TableSessions",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastMovedAtUtc",
                schema: "orders",
                table: "ORD_TableSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LastMovedByUserId",
                schema: "orders",
                table: "ORD_TableSessions",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastMovedFromTableId",
                schema: "orders",
                table: "ORD_TableSessions");
            migrationBuilder.DropColumn(
                name: "LastMovedFromTableName",
                schema: "orders",
                table: "ORD_TableSessions");
            migrationBuilder.DropColumn(
                name: "LastMovedAtUtc",
                schema: "orders",
                table: "ORD_TableSessions");
            migrationBuilder.DropColumn(
                name: "LastMovedByUserId",
                schema: "orders",
                table: "ORD_TableSessions");
        }
    }
}
