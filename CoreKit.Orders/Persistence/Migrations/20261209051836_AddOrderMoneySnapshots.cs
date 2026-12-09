using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderMoneySnapshots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "DiscountAmount",
                schema: "orders",
                table: "ORD_Orders",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "DiscountReason",
                schema: "orders",
                table: "ORD_Orders",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DiscountType",
                schema: "orders",
                table: "ORD_Orders",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                // D-118: existing rows are undiscounted orders — the default
                // must be the None member's stored name, not the scaffolded
                // empty string (which the enum conversion cannot read back).
                defaultValue: "None");

            migrationBuilder.AddColumn<decimal>(
                name: "DiscountValue",
                schema: "orders",
                table: "ORD_Orders",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "TaxAmount",
                schema: "orders",
                table: "ORD_Orders",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "TaxRatePercent",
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
                name: "DiscountAmount",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "DiscountReason",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "DiscountType",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "DiscountValue",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "TaxAmount",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "TaxRatePercent",
                schema: "orders",
                table: "ORD_Orders");
        }
    }
}
