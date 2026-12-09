using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPrepNotesAndImportDepth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PrepNotes",
                schema: "catalog",
                table: "CAT_Products",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ImageUrl",
                schema: "catalog",
                table: "CAT_ImportRows",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ModifierGroupsJson",
                schema: "catalog",
                table: "CAT_ImportRows",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PrepNotes",
                schema: "catalog",
                table: "CAT_ImportRows",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PrepNotes",
                schema: "catalog",
                table: "CAT_Products");

            migrationBuilder.DropColumn(
                name: "ImageUrl",
                schema: "catalog",
                table: "CAT_ImportRows");

            migrationBuilder.DropColumn(
                name: "ModifierGroupsJson",
                schema: "catalog",
                table: "CAT_ImportRows");

            migrationBuilder.DropColumn(
                name: "PrepNotes",
                schema: "catalog",
                table: "CAT_ImportRows");
        }
    }
}
