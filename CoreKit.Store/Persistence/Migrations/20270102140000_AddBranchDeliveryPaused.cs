using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <summary>
    /// Delivery-channel pause (2027-01-02): STO_Branches.DeliveryPaused
    /// stops NEW delivery orders at one branch only — pickup/dine-in
    /// keep trading, existing delivery orders continue. Default false:
    /// every existing branch wakes up delivering exactly as before.
    /// No new table, so no RLS policy or policied-table count change.
    /// Down drops the column (pause state is lost).
    /// </summary>
    public partial class AddBranchDeliveryPaused : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "DeliveryPaused",
                schema: "store",
                table: "STO_Branches",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DeliveryPaused",
                schema: "store",
                table: "STO_Branches");
        }
    }
}
