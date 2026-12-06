using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddImportSessionConfirmationKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ConfirmationKey",
                schema: "catalog",
                table: "CAT_ImportSessions",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ConfirmationKey",
                schema: "catalog",
                table: "CAT_ImportSessions");
        }
    }
}
