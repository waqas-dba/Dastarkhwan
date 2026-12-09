using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStoreDiscountApprovalThreshold : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "DiscountApprovalThresholdPercent",
                schema: "store",
                table: "STO_Stores",
                type: "numeric(5,2)",
                precision: 5,
                scale: 2,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DiscountApprovalThresholdPercent",
                schema: "store",
                table: "STO_Stores");
        }
    }
}
