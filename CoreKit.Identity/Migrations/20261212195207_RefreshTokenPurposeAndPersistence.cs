using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Migrations
{
    /// <inheritdoc />
    public partial class RefreshTokenPurposeAndPersistence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // T5 remember-me: every pre-existing family is a tenant
            // family issued as a persistent cookie, so the column
            // defaults backfill exactly that (NOT the CLR defaults EF
            // scaffolds). The model deliberately carries no
            // HasDefaultValue — see RefreshTokenConfiguration.
            migrationBuilder.AddColumn<bool>(
                name: "Persistent",
                schema: "identity",
                table: "Identity_RefreshTokens",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "Purpose",
                schema: "identity",
                table: "Identity_RefreshTokens",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "tenant");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // REV-T58-04: platform-purpose families must not survive the
            // rollback — under pre-T5 code they would be indistinguishable
            // from tenant families and accepted at tenant refresh.
            migrationBuilder.Sql(
                "DELETE FROM identity.\"Identity_RefreshTokens\" WHERE \"Purpose\" = 'platform';");

            migrationBuilder.DropColumn(
                name: "Persistent",
                schema: "identity",
                table: "Identity_RefreshTokens");

            migrationBuilder.DropColumn(
                name: "Purpose",
                schema: "identity",
                table: "Identity_RefreshTokens");
        }
    }
}
