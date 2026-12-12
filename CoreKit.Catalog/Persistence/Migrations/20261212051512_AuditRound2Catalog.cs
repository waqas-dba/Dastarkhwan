using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AuditRound2Catalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CAT_MenuItems_CAT_MenuSections_SectionId",
                schema: "catalog",
                table: "CAT_MenuItems");

            migrationBuilder.DropIndex(
                name: "IX_CAT_MenuItems_SectionId",
                schema: "catalog",
                table: "CAT_MenuItems");

            migrationBuilder.DropColumn(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_ProductVariants");

            migrationBuilder.DropColumn(
                name: "DescriptionUrdu",
                schema: "catalog",
                table: "CAT_Products");

            migrationBuilder.DropColumn(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_Products");

            migrationBuilder.DropColumn(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_Modifiers");

            migrationBuilder.DropColumn(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_ModifierGroups");

            migrationBuilder.DropColumn(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_MenuSections");

            migrationBuilder.DropColumn(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_Menus");

            migrationBuilder.DropColumn(
                name: "DescriptionUrdu",
                schema: "catalog",
                table: "CAT_MenuItems");

            migrationBuilder.DropColumn(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_ImportRows");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_CAT_Products_TenantId_Id",
                schema: "catalog",
                table: "CAT_Products",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_CAT_MenuSections_MenuId_Id",
                schema: "catalog",
                table: "CAT_MenuSections",
                columns: new[] { "MenuId", "Id" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_CAT_Menus_TenantId_Id",
                schema: "catalog",
                table: "CAT_Menus",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_CAT_ProductVariants_Price",
                schema: "catalog",
                table: "CAT_ProductVariants",
                sql: "CAST(\"Price\" AS NUMERIC) >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CAT_Products_BasePrice",
                schema: "catalog",
                table: "CAT_Products",
                sql: "\"BasePrice\" IS NULL OR CAST(\"BasePrice\" AS NUMERIC) >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CAT_Menus_Status",
                schema: "catalog",
                table: "CAT_Menus",
                sql: "\"Status\" IN ('Draft','Archived')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CAT_MenuItems_Price",
                schema: "catalog",
                table: "CAT_MenuItems",
                sql: "\"Price\" IS NULL OR CAST(\"Price\" AS NUMERIC) >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CAT_BranchItemOverrides_Price",
                schema: "catalog",
                table: "CAT_BranchItemOverrides",
                sql: "\"Price\" IS NULL OR CAST(\"Price\" AS NUMERIC) >= 0");

            migrationBuilder.AddForeignKey(
                name: "FK_CAT_MenuItems_CAT_MenuSections_MenuId_SectionId",
                schema: "catalog",
                table: "CAT_MenuItems",
                columns: new[] { "MenuId", "SectionId" },
                principalSchema: "catalog",
                principalTable: "CAT_MenuSections",
                principalColumns: new[] { "MenuId", "Id" },
                onDelete: ReferentialAction.Restrict);

            // C-A14 case-insensitive uniqueness backstops (see Store note).
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_CAT_MenuSections_MenuId_LowerName\" " +
                "ON catalog.\"CAT_MenuSections\" (\"MenuId\", lower(\"Name\"));");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_CAT_ProductVariants_ProductId_LowerName\" " +
                "ON catalog.\"CAT_ProductVariants\" (\"ProductId\", lower(\"Name\"));");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_CAT_ModifierGroups_ProductId_LowerName\" " +
                "ON catalog.\"CAT_ModifierGroups\" (\"ProductId\", lower(\"Name\"));");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_CAT_Modifiers_GroupId_LowerName\" " +
                "ON catalog.\"CAT_Modifiers\" (\"GroupId\", lower(\"Name\"));");
            // F-20 bounded published snapshot (generous cap).
            migrationBuilder.Sql(
                "ALTER TABLE catalog.\"CAT_PublishedMenus\" ADD CONSTRAINT \"CK_CAT_PublishedMenus_ContentLength\" " +
                "CHECK (octet_length(\"Content\"::text) <= 4194304);");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_PublishedMenus\" DROP CONSTRAINT IF EXISTS \"CK_CAT_PublishedMenus_ContentLength\";");
            migrationBuilder.Sql("DROP INDEX IF EXISTS catalog.\"UX_CAT_MenuSections_MenuId_LowerName\";");
            migrationBuilder.Sql("DROP INDEX IF EXISTS catalog.\"UX_CAT_ProductVariants_ProductId_LowerName\";");
            migrationBuilder.Sql("DROP INDEX IF EXISTS catalog.\"UX_CAT_ModifierGroups_ProductId_LowerName\";");
            migrationBuilder.Sql("DROP INDEX IF EXISTS catalog.\"UX_CAT_Modifiers_GroupId_LowerName\";");
            migrationBuilder.DropForeignKey(
                name: "FK_CAT_MenuItems_CAT_MenuSections_MenuId_SectionId",
                schema: "catalog",
                table: "CAT_MenuItems");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CAT_ProductVariants_Price",
                schema: "catalog",
                table: "CAT_ProductVariants");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_CAT_Products_TenantId_Id",
                schema: "catalog",
                table: "CAT_Products");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CAT_Products_BasePrice",
                schema: "catalog",
                table: "CAT_Products");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_CAT_MenuSections_MenuId_Id",
                schema: "catalog",
                table: "CAT_MenuSections");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_CAT_Menus_TenantId_Id",
                schema: "catalog",
                table: "CAT_Menus");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CAT_Menus_Status",
                schema: "catalog",
                table: "CAT_Menus");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CAT_MenuItems_Price",
                schema: "catalog",
                table: "CAT_MenuItems");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CAT_BranchItemOverrides_Price",
                schema: "catalog",
                table: "CAT_BranchItemOverrides");

            migrationBuilder.AddColumn<string>(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_ProductVariants",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DescriptionUrdu",
                schema: "catalog",
                table: "CAT_Products",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_Products",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_Modifiers",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_MenuSections",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_Menus",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DescriptionUrdu",
                schema: "catalog",
                table: "CAT_MenuItems",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NameUrdu",
                schema: "catalog",
                table: "CAT_ImportRows",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuItems_SectionId",
                schema: "catalog",
                table: "CAT_MenuItems",
                column: "SectionId");

            migrationBuilder.AddForeignKey(
                name: "FK_CAT_MenuItems_CAT_MenuSections_SectionId",
                schema: "catalog",
                table: "CAT_MenuItems",
                column: "SectionId",
                principalSchema: "catalog",
                principalTable: "CAT_MenuSections",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
