using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddBranchHoursNonZeroLengthCheck : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // DBA-9: the service rejects zero-length intervals (an interval may not
            // open and close at the same time — there is no 24-hour encoding), but
            // STO_BranchHours had no database backstop, unlike its sibling shape
            // checks; direct SQL could insert a row the evaluator reads as
            // open-all-day spill. The constraint rejects exactly OpenTime ==
            // CloseTime and nothing the service accepts (overnight intervals have
            // CloseTime < OpenTime and pass). Portability: the check needs only
            // distinctness, never ordering — PostgreSQL compares native time
            // values, and SQLite compares EF Core's canonical TimeOnly TEXT, where
            // equal times store identically. No CAST (the ST-03 lesson concerned
            // range comparisons over decimal-as-TEXT, whose ordering breaks;
            // inequality does not depend on ordering).
            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_BranchHours_NonZeroLength",
                schema: "store",
                table: "STO_BranchHours",
                sql: "\"OpenTime\" <> \"CloseTime\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_BranchHours_NonZeroLength",
                schema: "store",
                table: "STO_BranchHours");
        }
    }
}
