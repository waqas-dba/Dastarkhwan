using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddUserEnrollmentTokenExpiry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // D-102: SEC-04 brings the MFA enrollment token onto the house
            // stored-token standard — hash at rest plus an expiry. The token
            // column itself (D-096) already exists; this migration adds only
            // its expiry companion. Verified with the EF model differ: exactly
            // this one operation was pending before, zero after.
            migrationBuilder.AddColumn<DateTime>(
                name: "EnrollmentTokenExpiresAt",
                schema: "identity",
                table: "Identity_Users",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EnrollmentTokenExpiresAt",
                schema: "identity",
                table: "Identity_Users");
        }
    }
}
