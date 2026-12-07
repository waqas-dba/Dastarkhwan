using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddImportSessionSkippedCount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SkippedCount",
                schema: "catalog",
                table: "CAT_ImportSessions",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SkippedCount",
                schema: "catalog",
                table: "CAT_ImportSessions");
        }
    }
}
