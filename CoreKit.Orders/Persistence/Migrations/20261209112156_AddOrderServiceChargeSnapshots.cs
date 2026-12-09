using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderServiceChargeSnapshots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "ServiceChargeAmount",
                schema: "orders",
                table: "ORD_Orders",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "ServiceChargeRatePercent",
                schema: "orders",
                table: "ORD_Orders",
                type: "numeric(5,2)",
                precision: 5,
                scale: 2,
                nullable: false,
                defaultValue: 0m);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ServiceChargeAmount",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "ServiceChargeRatePercent",
                schema: "orders",
                table: "ORD_Orders");
        }
    }
}
