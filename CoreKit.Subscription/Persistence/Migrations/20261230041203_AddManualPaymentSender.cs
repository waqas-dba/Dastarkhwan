using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddManualPaymentSender : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SenderMobile",
                schema: "subscription",
                table: "SUB_ManualPayments",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SenderName",
                schema: "subscription",
                table: "SUB_ManualPayments",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SenderMobile",
                schema: "subscription",
                table: "SUB_ManualPayments");

            migrationBuilder.DropColumn(
                name: "SenderName",
                schema: "subscription",
                table: "SUB_ManualPayments");
        }
    }
}
