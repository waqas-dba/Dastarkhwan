using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSubscriptionGraceExtension : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "GraceExtensionDays",
                schema: "subscription",
                table: "SUB_Subscriptions",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GraceExtensionDays",
                schema: "subscription",
                table: "SUB_Subscriptions");
        }
    }
}
