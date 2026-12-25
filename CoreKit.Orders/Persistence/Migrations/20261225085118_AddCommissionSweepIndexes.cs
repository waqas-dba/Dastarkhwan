using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCommissionSweepIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_ORD_OrderStatusHistory_CommissionSweep",
                schema: "orders",
                table: "ORD_OrderStatusHistory",
                columns: new[] { "ToStatus", "CreatedAtUtc", "OrderId" });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_OrderPayments_CommissionSweep",
                schema: "orders",
                table: "ORD_OrderPayments",
                columns: new[] { "Status", "CreatedAtUtc", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ORD_OrderStatusHistory_CommissionSweep",
                schema: "orders",
                table: "ORD_OrderStatusHistory");

            migrationBuilder.DropIndex(
                name: "IX_ORD_OrderPayments_CommissionSweep",
                schema: "orders",
                table: "ORD_OrderPayments");
        }
    }
}
