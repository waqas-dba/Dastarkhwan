using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStoreTaxAndBranchDeliverySettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "TaxRatePercent",
                schema: "store",
                table: "STO_Stores",
                type: "numeric(5,2)",
                precision: 5,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "DeliveryFeeAmount",
                schema: "store",
                table: "STO_Branches",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "DeliveryRadiusKm",
                schema: "store",
                table: "STO_Branches",
                type: "numeric(8,2)",
                precision: 8,
                scale: 2,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TaxRatePercent",
                schema: "store",
                table: "STO_Stores");

            migrationBuilder.DropColumn(
                name: "DeliveryFeeAmount",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropColumn(
                name: "DeliveryRadiusKm",
                schema: "store",
                table: "STO_Branches");
        }
    }
}
