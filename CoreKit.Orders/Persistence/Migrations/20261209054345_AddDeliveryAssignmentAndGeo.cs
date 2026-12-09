using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDeliveryAssignmentAndGeo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AssignedRiderAtUtc",
                schema: "orders",
                table: "ORD_Orders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AssignedRiderByUserId",
                schema: "orders",
                table: "ORD_Orders",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AssignedRiderUserId",
                schema: "orders",
                table: "ORD_Orders",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DeliveryDistanceKm",
                schema: "orders",
                table: "ORD_Orders",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DeliveryLatitude",
                schema: "orders",
                table: "ORD_Orders",
                type: "numeric(8,6)",
                precision: 8,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DeliveryLongitude",
                schema: "orders",
                table: "ORD_Orders",
                type: "numeric(9,6)",
                precision: 9,
                scale: 6,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AssignedRiderAtUtc",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "AssignedRiderByUserId",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "AssignedRiderUserId",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "DeliveryDistanceKm",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "DeliveryLatitude",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "DeliveryLongitude",
                schema: "orders",
                table: "ORD_Orders");
        }
    }
}
