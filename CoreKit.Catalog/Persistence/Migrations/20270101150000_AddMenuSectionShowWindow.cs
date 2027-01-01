using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <summary>
    /// Seasonal group (Ramadan): CAT_MenuSections gains nullable
    /// ShowFrom/ShowTo shop-local dates (inclusive; null leg = open,
    /// both null = always shows, the existing-row meaning — no
    /// backfill). The window freezes into the published snapshot and
    /// readers hide the group outside it at read time in the shop
    /// timezone. Check constraint backstops ShowFrom &lt;= ShowTo.
    /// RLS: no new table — CAT_MenuSections already carries its
    /// child-via-parent FORCE policy, which covers the new columns
    /// unchanged (policied-table count unchanged).
    /// Down drops the constraint and columns (windows are lost;
    /// groups read always-showing under a re-applied Up).
    /// </summary>
    public partial class AddMenuSectionShowWindow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "ShowFrom",
                schema: "catalog",
                table: "CAT_MenuSections",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ShowTo",
                schema: "catalog",
                table: "CAT_MenuSections",
                type: "date",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_CAT_MenuSections_ShowWindow",
                schema: "catalog",
                table: "CAT_MenuSections",
                sql: "\"ShowFrom\" IS NULL OR \"ShowTo\" IS NULL OR \"ShowFrom\" <= \"ShowTo\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_CAT_MenuSections_ShowWindow",
                schema: "catalog",
                table: "CAT_MenuSections");

            migrationBuilder.DropColumn(
                name: "ShowFrom",
                schema: "catalog",
                table: "CAT_MenuSections");

            migrationBuilder.DropColumn(
                name: "ShowTo",
                schema: "catalog",
                table: "CAT_MenuSections");
        }
    }
}
