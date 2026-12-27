using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <summary>
    /// Draft age (Phase 4 D5d, 2026-12-27): CAT_Menus gains the nullable
    /// DraftChangedAtUtc stamp — when the draft first diverged from the
    /// live snapshot, so the owner can read "unpublished changes since …"
    /// honestly. Additive only; no existing column or row changes shape.
    /// Legacy backfill: a menu that ALREADY carries unpublished changes
    /// (draft revision differs from its snapshot's, snapshot unreadable/
    /// missing, or an unpublished draft with edits/content) gets the
    /// unknown-age sentinel (year 1 — CatalogMenu.DraftChangedAtUnknown),
    /// which every DTO reads as null: the age is unknown and is never
    /// invented, and a later edit cannot re-stamp a younger age over
    /// changes that predate this column. Clean published menus and
    /// untouched drafts stay null and stamp truly on their next edit;
    /// publishing clears sentinel and stamp alike.
    /// RLS: no new table — CAT_Menus already carries the FORCE tenant
    /// policy, which is row-level and covers the new column unchanged
    /// (policied-table count unchanged). The backfill runs under the
    /// system scope the policy admits, like earlier data migrations.
    /// Down drops the column (draft ages are lost; menus read unknown
    /// until their next publish/edit cycle under a re-applied Up).
    /// </summary>
    public partial class AddMenuDraftChangedAtUtc : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DraftChangedAtUtc",
                schema: "catalog",
                table: "CAT_Menus",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql("SET app.is_system = 'true';");
            migrationBuilder.Sql(
                "UPDATE catalog.\"CAT_Menus\" m\n" +
                "SET \"DraftChangedAtUtc\" = '0001-01-01 00:00:00+00'::timestamptz\n" +
                "WHERE m.\"Status\" <> 'Archived'\n" +
                "  AND (\n" +
                "    (m.\"PublishedSnapshotId\" IS NOT NULL AND NOT EXISTS (\n" +
                "        SELECT 1 FROM catalog.\"CAT_PublishedMenus\" p\n" +
                "        WHERE p.\"Id\" = m.\"PublishedSnapshotId\"\n" +
                "          AND p.\"MenuId\" = m.\"Id\"\n" +
                "          AND p.\"SourceDraftVersion\" = m.\"Version\"\n" +
                "          AND p.\"Content\"->>'sourceDraftVersion' = m.\"Version\"::text))\n" +
                "    OR (m.\"PublishedSnapshotId\" IS NULL AND (\n" +
                "        m.\"Version\" > 0\n" +
                "        OR EXISTS (SELECT 1 FROM catalog.\"CAT_MenuItems\" i\n" +
                "                   WHERE i.\"MenuId\" = m.\"Id\")))\n" +
                "  );");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DraftChangedAtUtc",
                schema: "catalog",
                table: "CAT_Menus");
        }
    }
}
