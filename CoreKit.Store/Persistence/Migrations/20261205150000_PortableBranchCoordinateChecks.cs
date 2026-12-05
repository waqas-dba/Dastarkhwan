using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PortableBranchCoordinateChecks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_Branches_LatitudeRange",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_Branches_LongitudeRange",
                schema: "store",
                table: "STO_Branches");

            // CAST forces a numeric comparison on providers that store decimal as
            // TEXT (SQLite, the test provider); on PostgreSQL numeric it is a no-op.
            // Without it the bare comparison is always false under SQLite's type
            // ordering and every valid coordinate is rejected (CI run #166).
            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_Branches_LatitudeRange",
                schema: "store",
                table: "STO_Branches",
                sql: "\"Latitude\" IS NULL OR (CAST(\"Latitude\" AS NUMERIC) >= -90 AND CAST(\"Latitude\" AS NUMERIC) <= 90)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_Branches_LongitudeRange",
                schema: "store",
                table: "STO_Branches",
                sql: "\"Longitude\" IS NULL OR (CAST(\"Longitude\" AS NUMERIC) >= -180 AND CAST(\"Longitude\" AS NUMERIC) <= 180)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_Branches_LatitudeRange",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_Branches_LongitudeRange",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_Branches_LatitudeRange",
                schema: "store",
                table: "STO_Branches",
                sql: "\"Latitude\" IS NULL OR (\"Latitude\" >= -90 AND \"Latitude\" <= 90)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_Branches_LongitudeRange",
                schema: "store",
                table: "STO_Branches",
                sql: "\"Longitude\" IS NULL OR (\"Longitude\" >= -180 AND \"Longitude\" <= 180)");
        }
    }
}
