using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddUserEnrollmentToken : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // D-096: the A-1 MFA enrollment token (e3dd1fc) shipped the User.EnrollmentToken
            // property and a hand-edited snapshot declaring character varying(256), but no
            // migration and no entity configuration — the live model produced unbounded text,
            // EF's pending-changes check aborted every MigrateAsync, and no migration-built
            // database had the column the enrollment paths query. The configuration now
            // carries HasMaxLength(256) (the snapshot's declared shape) and this migration
            // creates the column to match.
            migrationBuilder.AddColumn<string>(
                name: "EnrollmentToken",
                schema: "identity",
                table: "Identity_Users",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EnrollmentToken",
                schema: "identity",
                table: "Identity_Users");
        }
    }
}
