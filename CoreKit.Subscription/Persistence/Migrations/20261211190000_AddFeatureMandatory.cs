using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <summary>
    /// B2 (2026-12-11): mandatory features become real backend state. The
    /// platform plan designer already sent <c>mandatory</c> on feature
    /// create/edit and enforced it in the UI, but the backend had no column,
    /// so the flag was silently dropped. Existing features default to not
    /// mandatory — no plan's publish/assign behaviour changes until the
    /// owner flags a feature (the service guards that transition so live
    /// plans are never silently made unassignable).
    /// </summary>
    public partial class AddFeatureMandatory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Mandatory",
                schema: "subscription",
                table: "SUB_Features",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Mandatory",
                schema: "subscription",
                table: "SUB_Features");
        }
    }
}
