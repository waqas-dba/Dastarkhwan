using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemoveBranchDeliveryColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Delivery extraction: values were backfilled into
            // delivery."DEL_BranchDeliverySettings" by the Delivery
            // Initial migration, which runs BEFORE this one. DDL only —
            // no data statement, so no RLS system GUC is needed here.
            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_Branches_DeliveryAreaType",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropColumn(
                name: "DeliveryAreaType",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropColumn(
                name: "DeliveryEnabled",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropColumn(
                name: "DeliveryFeeAmount",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropColumn(
                name: "DeliveryPolygonJson",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropColumn(
                name: "DeliveryRadiusKm",
                schema: "store",
                table: "STO_Branches");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DeliveryAreaType",
                schema: "store",
                table: "STO_Branches",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "radius");

            migrationBuilder.AddColumn<bool>(
                name: "DeliveryEnabled",
                schema: "store",
                table: "STO_Branches",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "DeliveryFeeAmount",
                schema: "store",
                table: "STO_Branches",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "DeliveryPolygonJson",
                schema: "store",
                table: "STO_Branches",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "DeliveryRadiusKm",
                schema: "store",
                table: "STO_Branches",
                type: "numeric(8,2)",
                precision: 8,
                scale: 2,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_Branches_DeliveryAreaType",
                schema: "store",
                table: "STO_Branches",
                sql: "\"DeliveryAreaType\" IN ('radius','polygon')");
        }
    }
}
