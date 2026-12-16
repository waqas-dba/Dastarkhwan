using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <summary>
    /// Delivery zone snapshot on orders (2026-12-16): matched zone id
    /// (plain historical value, NO foreign key to the live zone) + zone
    /// name as sold, frozen at placement beside the existing fee
    /// (DeliveryCharge) and coordinate snapshots. Zone edit/delete never
    /// touches order history. Owner-applied.
    /// </summary>
    public partial class AddOrderDeliveryZoneSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "DeliveryZoneId",
                schema: "orders",
                table: "ORD_Orders",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeliveryZoneName",
                schema: "orders",
                table: "ORD_Orders",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DeliveryZoneId",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "DeliveryZoneName",
                schema: "orders",
                table: "ORD_Orders");
        }
    }
}
