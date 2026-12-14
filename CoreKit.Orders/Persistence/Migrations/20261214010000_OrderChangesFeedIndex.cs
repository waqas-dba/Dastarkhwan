using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OrderChangesFeedIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_ORD_Orders_TenantId_UpdatedAtUtc_Id",
                schema: "orders",
                table: "ORD_Orders",
                columns: new[] { "TenantId", "UpdatedAtUtc", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ORD_Orders_TenantId_UpdatedAtUtc_Id",
                schema: "orders",
                table: "ORD_Orders");
        }
    }
}
