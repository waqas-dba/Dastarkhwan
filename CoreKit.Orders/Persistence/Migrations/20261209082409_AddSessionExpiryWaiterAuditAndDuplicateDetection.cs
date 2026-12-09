using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSessionExpiryWaiterAuditAndDuplicateDetection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ExpiresAtUtc",
                schema: "orders",
                table: "ORD_TableSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "WaiterAssignedAtUtc",
                schema: "orders",
                table: "ORD_TableSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "WaiterAssignedByUserId",
                schema: "orders",
                table: "ORD_TableSessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DuplicateLineHash",
                schema: "orders",
                table: "ORD_Orders",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsPossibleDuplicate",
                schema: "orders",
                table: "ORD_Orders",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsPossibleDuplicate",
                schema: "orders",
                table: "ORD_OrderNotifications",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_ORD_Orders_TenantId_BranchId_DuplicateLineHash_CreatedAtUtc",
                schema: "orders",
                table: "ORD_Orders",
                columns: new[] { "TenantId", "BranchId", "DuplicateLineHash", "CreatedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ORD_Orders_TenantId_BranchId_DuplicateLineHash_CreatedAtUtc",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "ExpiresAtUtc",
                schema: "orders",
                table: "ORD_TableSessions");

            migrationBuilder.DropColumn(
                name: "WaiterAssignedAtUtc",
                schema: "orders",
                table: "ORD_TableSessions");

            migrationBuilder.DropColumn(
                name: "WaiterAssignedByUserId",
                schema: "orders",
                table: "ORD_TableSessions");

            migrationBuilder.DropColumn(
                name: "DuplicateLineHash",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "IsPossibleDuplicate",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "IsPossibleDuplicate",
                schema: "orders",
                table: "ORD_OrderNotifications");
        }
    }
}
