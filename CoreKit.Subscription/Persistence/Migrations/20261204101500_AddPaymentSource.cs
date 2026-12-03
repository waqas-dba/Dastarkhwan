using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Every payment that exists today entered through the tenant-side submit
            // endpoint — the only creation path before D-029 — so the column default
            // backfills them all as TenantSubmitted. PlatformRecorded (and, later,
            // Gateway) rows are only created by their own paths from now on.
            migrationBuilder.AddColumn<string>(
                name: "Source",
                schema: "subscription",
                table: "SUB_ManualPayments",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "TenantSubmitted");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Source",
                schema: "subscription",
                table: "SUB_ManualPayments");
        }
    }
}
