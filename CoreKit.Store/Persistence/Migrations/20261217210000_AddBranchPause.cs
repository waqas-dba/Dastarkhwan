using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <summary>
    /// Manual branch pause (OB-14, 2026-12-17): nullable PausedAtUtc /
    /// PausedUntilUtc timestamptz on STO_Branches. Both null = not
    /// paused (every existing branch); PausedAtUtc set with
    /// PausedUntilUtc null = paused until the owner resumes; a future
    /// PausedUntilUtc = auto-resume then, evaluated per verdict (no
    /// job). No backfill, no new table — STO_Branches is already
    /// RLS-policied and the columns inherit it. Owner-applied; the SQL
    /// is idempotent (IF NOT EXISTS) so a manual re-run after a
    /// partial apply is safe, matching the house migration shape.
    /// </summary>
    public partial class AddBranchPause : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" ADD COLUMN IF NOT EXISTS \"PausedAtUtc\" timestamp with time zone;");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" ADD COLUMN IF NOT EXISTS \"PausedUntilUtc\" timestamp with time zone;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" DROP COLUMN IF EXISTS \"PausedUntilUtc\";");
            migrationBuilder.Sql(
                "ALTER TABLE store.\"STO_Branches\" DROP COLUMN IF EXISTS \"PausedAtUtc\";");
        }
    }
}
