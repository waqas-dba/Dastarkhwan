using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddBranchPaymentMethods : Migration
    {
        /// <inheritdoc />
        // D-125 (B-07): the three payment-method toggles backfill TRUE —
        // hand-adjusted from the scaffolded false. Before B-07 every method
        // was implicitly accepted, so an existing branch must wake up
        // accepting all three; the scaffold's CLR-default false would have
        // silently switched every existing branch to accepting nothing.
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "CashAtCounterEnabled",
                schema: "store",
                table: "STO_Branches",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "CashOnDeliveryEnabled",
                schema: "store",
                table: "STO_Branches",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "ManualTransferEnabled",
                schema: "store",
                table: "STO_Branches",
                type: "boolean",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CashAtCounterEnabled",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropColumn(
                name: "CashOnDeliveryEnabled",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropColumn(
                name: "ManualTransferEnabled",
                schema: "store",
                table: "STO_Branches");
        }
    }
}
