using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AuditRound2Orders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ProductNameUrdu",
                schema: "orders",
                table: "ORD_OrderItems");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_ORD_Orders_TenantId_Id",
                schema: "orders",
                table: "ORD_Orders",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_ORD_Orders_Geo",
                schema: "orders",
                table: "ORD_Orders",
                sql: "(\"DeliveryLatitude\" IS NULL OR (CAST(\"DeliveryLatitude\" AS NUMERIC) >= -90 AND CAST(\"DeliveryLatitude\" AS NUMERIC) <= 90)) AND (\"DeliveryLongitude\" IS NULL OR (CAST(\"DeliveryLongitude\" AS NUMERIC) >= -180 AND CAST(\"DeliveryLongitude\" AS NUMERIC) <= 180))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ORD_Orders_Money",
                schema: "orders",
                table: "ORD_Orders",
                sql: "CAST(\"Subtotal\" AS NUMERIC) >= 0 AND CAST(\"Total\" AS NUMERIC) >= 0 AND CAST(\"AmountPaid\" AS NUMERIC) >= 0 AND CAST(\"AmountRefunded\" AS NUMERIC) >= 0 AND CAST(\"AmountRefunded\" AS NUMERIC) <= CAST(\"AmountPaid\" AS NUMERIC) AND CAST(\"DeliveryCharge\" AS NUMERIC) >= 0 AND CAST(\"DiscountAmount\" AS NUMERIC) >= 0 AND CAST(\"TaxAmount\" AS NUMERIC) >= 0 AND CAST(\"ServiceChargeAmount\" AS NUMERIC) >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ORD_Orders_OrderStatus",
                schema: "orders",
                table: "ORD_Orders",
                sql: "\"OrderStatus\" IN ('PendingConfirmation','Confirmed','Preparing','Ready','Completed','Rejected','Cancelled')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ORD_Orders_OrderType",
                schema: "orders",
                table: "ORD_Orders",
                sql: "\"OrderType\" IN ('Takeaway','WalkIn','Delivery','DineIn')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ORD_Orders_PaymentStatus",
                schema: "orders",
                table: "ORD_Orders",
                sql: "\"PaymentStatus\" IN ('Unpaid','Pending','Paid','Failed','Refunded')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ORD_OrderPayments_Amount",
                schema: "orders",
                table: "ORD_OrderPayments",
                sql: "CAST(\"Amount\" AS NUMERIC) > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ORD_OrderItems_QuantityPrice",
                schema: "orders",
                table: "ORD_OrderItems",
                sql: "\"Quantity\" > 0 AND CAST(\"UnitPrice\" AS NUMERIC) >= 0 AND CAST(\"LineTotal\" AS NUMERIC) >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropUniqueConstraint(
                name: "AK_ORD_Orders_TenantId_Id",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ORD_Orders_Geo",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ORD_Orders_Money",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ORD_Orders_OrderStatus",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ORD_Orders_OrderType",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ORD_Orders_PaymentStatus",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ORD_OrderPayments_Amount",
                schema: "orders",
                table: "ORD_OrderPayments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ORD_OrderItems_QuantityPrice",
                schema: "orders",
                table: "ORD_OrderItems");

            migrationBuilder.AddColumn<string>(
                name: "ProductNameUrdu",
                schema: "orders",
                table: "ORD_OrderItems",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);
        }
    }
}
