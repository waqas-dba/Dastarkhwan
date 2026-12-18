using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderReceiptSnapshots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BranchNameSnapshot",
                schema: "orders",
                table: "ORD_Orders",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StoreNameSnapshot",
                schema: "orders",
                table: "ORD_Orders",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DiscountType",
                schema: "orders",
                table: "ORD_OrderItems",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DiscountValue",
                schema: "orders",
                table: "ORD_OrderItems",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "OriginalUnitPrice",
                schema: "orders",
                table: "ORD_OrderItems",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SavingsAmount",
                schema: "orders",
                table: "ORD_OrderItems",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BranchNameSnapshot",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "StoreNameSnapshot",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "DiscountType",
                schema: "orders",
                table: "ORD_OrderItems");

            migrationBuilder.DropColumn(
                name: "DiscountValue",
                schema: "orders",
                table: "ORD_OrderItems");

            migrationBuilder.DropColumn(
                name: "OriginalUnitPrice",
                schema: "orders",
                table: "ORD_OrderItems");

            migrationBuilder.DropColumn(
                name: "SavingsAmount",
                schema: "orders",
                table: "ORD_OrderItems");
        }
    }
}
