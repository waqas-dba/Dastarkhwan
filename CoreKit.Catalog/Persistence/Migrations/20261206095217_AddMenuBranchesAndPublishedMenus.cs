using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMenuBranchesAndPublishedMenus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CAT_MenuBranches",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MenuId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_MenuBranches", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CAT_MenuBranches_CAT_Menus_MenuId",
                        column: x => x.MenuId,
                        principalSchema: "catalog",
                        principalTable: "CAT_Menus",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CAT_PublishedMenus",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    MenuId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublishedVersion = table.Column<int>(type: "integer", nullable: false),
                    SourceDraftVersion = table.Column<int>(type: "integer", nullable: false),
                    Content = table.Column<string>(type: "jsonb", nullable: false),
                    PublishedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PublishedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_PublishedMenus", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuBranches_BranchId",
                schema: "catalog",
                table: "CAT_MenuBranches",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_MenuBranches_MenuId_BranchId",
                schema: "catalog",
                table: "CAT_MenuBranches",
                columns: new[] { "MenuId", "BranchId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CAT_PublishedMenus_MenuId_PublishedVersion",
                schema: "catalog",
                table: "CAT_PublishedMenus",
                columns: new[] { "MenuId", "PublishedVersion" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CAT_PublishedMenus_TenantId_StoreId",
                schema: "catalog",
                table: "CAT_PublishedMenus",
                columns: new[] { "TenantId", "StoreId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CAT_MenuBranches",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "CAT_PublishedMenus",
                schema: "catalog");
        }
    }
}
