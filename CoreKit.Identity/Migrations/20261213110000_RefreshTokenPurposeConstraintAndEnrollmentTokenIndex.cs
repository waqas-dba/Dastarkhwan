using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Identity.Migrations
{
    /// <inheritdoc />
    public partial class RefreshTokenPurposeConstraintAndEnrollmentTokenIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // AUTH-PL-07: hand-written following the
            // 20261212195207_RefreshTokenPurposeAndPersistence pattern
            // (no dotnet/EF scaffolding in the authoring sandbox; the
            // snapshot + designer were updated in the same commit and
            // MigrationSnapshotTests pin snapshot == live model facets).
            //
            // 1. RevokedReason: unbounded text -> varchar(64). Every reason
            //    the code writes is a short constant
            //    (RefreshTokenRevokedReasons + "platform_login" +
            //    "EmployeeActivated" from EmployeeAccountProvisioner —
            //    REV-D-02 comment fix), so no live value can exceed the
            //    bound. Preflight queries: DEPLOYMENT.md §3.
            migrationBuilder.AlterColumn<string>(
                name: "RevokedReason",
                schema: "identity",
                table: "Identity_RefreshTokens",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);

            // 2. Purpose vocabulary closed at the database. All existing
            //    rows are 'tenant' (pre-T5 default) or 'platform' (T5), so
            //    the constraint validates against live data as-is.
            migrationBuilder.AddCheckConstraint(
                name: "CK_Identity_RefreshTokens_Purpose",
                schema: "identity",
                table: "Identity_RefreshTokens",
                sql: "\"Purpose\" IN ('tenant', 'platform')");

            // 3. One live enrollment-token hash per user, enforced by the
            //    database. Hashes are 256-bit random-token SHA-256 values;
            //    duplicates cannot exist in live data short of corruption,
            //    in which case index creation fails loudly at deploy time
            //    rather than silently admitting ambiguous revocation.
            migrationBuilder.CreateIndex(
                name: "UX_Identity_Users_EnrollmentToken",
                schema: "identity",
                table: "Identity_Users",
                column: "EnrollmentToken",
                unique: true,
                filter: "\"EnrollmentToken\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_Identity_Users_EnrollmentToken",
                schema: "identity",
                table: "Identity_Users");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Identity_RefreshTokens_Purpose",
                schema: "identity",
                table: "Identity_RefreshTokens");

            migrationBuilder.AlterColumn<string>(
                name: "RevokedReason",
                schema: "identity",
                table: "Identity_RefreshTokens",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64,
                oldNullable: true);
        }
    }
}
