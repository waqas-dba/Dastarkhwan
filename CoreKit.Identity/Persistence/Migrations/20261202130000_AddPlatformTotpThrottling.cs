using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformTotpThrottling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PlatformTotpFailedCount",
                schema: "identity",
                table: "Identity_Users",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "PlatformTotpLockoutEnd",
                schema: "identity",
                table: "Identity_Users",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "PlatformTotpFailedCount", schema: "identity", table: "Identity_Users");
            migrationBuilder.DropColumn(name: "PlatformTotpLockoutEnd", schema: "identity", table: "Identity_Users");
        }
    }
}
