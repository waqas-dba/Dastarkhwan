using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRefreshTokenFamilyIdIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // DBA-4: family-wide reuse-detection probes and revocations in
            // RefreshTokenRepository filter on FamilyId alone; the column was the
            // only hot-path filter on Identity_RefreshTokens without an index.
            migrationBuilder.CreateIndex(
                name: "IX_Identity_RefreshTokens_FamilyId",
                schema: "identity",
                table: "Identity_RefreshTokens",
                column: "FamilyId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Identity_RefreshTokens_FamilyId",
                schema: "identity",
                table: "Identity_RefreshTokens");
        }
    }
}
