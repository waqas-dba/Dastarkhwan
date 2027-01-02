using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <summary>
    /// Clean-address rule (2027-01-02): STO_StoreDomains.FormerPrimaryAtUtc
    /// stamps when a main address was demoted by a primary switch, so the
    /// old address 301-redirects to the current main address instead of
    /// going dark — while a proved-but-never-main address (null) still
    /// does not open. Nullable, no default: every existing domain wakes
    /// up exactly as before (a domain demoted before this column existed
    /// reads as never-main until it is chosen main and switched away
    /// again). No new table, so no RLS policy or policied-table count
    /// change. Down drops the column (old-address redirect state is lost).
    /// </summary>
    public partial class AddDomainFormerPrimary : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<System.DateTime>(
                name: "FormerPrimaryAtUtc",
                schema: "store",
                table: "STO_StoreDomains",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FormerPrimaryAtUtc",
                schema: "store",
                table: "STO_StoreDomains");
        }
    }
}
