using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <summary>
    /// Owner ruling 2026-12-13: plan category is removed end-to-end
    /// (contracts, validation, domain, search and this column). The plan
    /// table and all other plan functionality remain. Down re-adds the
    /// column empty — the dropped values are not recoverable, by design.
    /// </summary>
    public partial class RemovePlanCategory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Category",
                schema: "subscription",
                table: "SUB_Plans");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Category",
                schema: "subscription",
                table: "SUB_Plans",
                type: "character varying(40)",
                maxLength: 40,
                nullable: false,
                defaultValue: "");
        }
    }
}
