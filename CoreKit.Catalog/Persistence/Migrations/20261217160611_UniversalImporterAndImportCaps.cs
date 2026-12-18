using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <summary>
    /// Universal importer entity coverage + concurrent-import caps
    /// (CTO-02/CTO-03, 2026-12-17). Staged rows gain a kind
    /// (Product/Category/AddOnGroup/AddOnAssignment/Deal/Discount/
    /// BranchOverride, default Product backfilling existing rows) and a
    /// JSON payload for the kind-specific legs, in the existing
    /// ModifierGroupsJson pattern. Idempotency: sessions carry the
    /// client's stage key (unique per store where present) and rows
    /// carry the append part key that staged them, so retried sends
    /// answer the staged list instead of duplicating it. No new tables,
    /// so no RLS policy changes (CAT_ImportRows stays grandchild-via-
    /// session; CAT_ImportSessions keeps its tenant policy).
    /// </summary>
    public partial class UniversalImporterAndImportCaps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ClientStageKey",
                schema: "catalog",
                table: "CAT_ImportSessions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AppendPartKey",
                schema: "catalog",
                table: "CAT_ImportRows",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EntityKind",
                schema: "catalog",
                table: "CAT_ImportRows",
                type: "character varying(24)",
                maxLength: 24,
                nullable: false,
                defaultValue: "Product");

            migrationBuilder.AddColumn<string>(
                name: "EntityPayloadJson",
                schema: "catalog",
                table: "CAT_ImportRows",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ImportSessions_StoreId_ClientStageKey",
                schema: "catalog",
                table: "CAT_ImportSessions",
                columns: new[] { "StoreId", "ClientStageKey" },
                unique: true,
                filter: "\"ClientStageKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ImportRows_SessionId_AppendPartKey",
                schema: "catalog",
                table: "CAT_ImportRows",
                columns: new[] { "SessionId", "AppendPartKey" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CAT_ImportSessions_StoreId_ClientStageKey",
                schema: "catalog",
                table: "CAT_ImportSessions");

            migrationBuilder.DropIndex(
                name: "IX_CAT_ImportRows_SessionId_AppendPartKey",
                schema: "catalog",
                table: "CAT_ImportRows");

            migrationBuilder.DropColumn(
                name: "ClientStageKey",
                schema: "catalog",
                table: "CAT_ImportSessions");

            migrationBuilder.DropColumn(
                name: "AppendPartKey",
                schema: "catalog",
                table: "CAT_ImportRows");

            migrationBuilder.DropColumn(
                name: "EntityKind",
                schema: "catalog",
                table: "CAT_ImportRows");

            migrationBuilder.DropColumn(
                name: "EntityPayloadJson",
                schema: "catalog",
                table: "CAT_ImportRows");
        }
    }
}
