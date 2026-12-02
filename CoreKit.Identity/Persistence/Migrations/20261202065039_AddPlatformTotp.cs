using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformTotp : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PlatformTotpSecret",
                schema: "identity",
                table: "Identity_Users",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PlatformTotpEnabled",
                schema: "identity",
                table: "Identity_Users",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "PlatformTotpSecret", schema: "identity", table: "Identity_Users");
            migrationBuilder.DropColumn(name: "PlatformTotpEnabled", schema: "identity", table: "Identity_Users");
        }
    }
}
