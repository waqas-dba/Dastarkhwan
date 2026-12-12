using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AuditRound2Store : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_STO_Branches_STO_Stores_StoreId",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropForeignKey(
                name: "FK_STO_BranchTables_STO_BranchSections_SectionId",
                schema: "store",
                table: "STO_BranchTables");

            migrationBuilder.DropForeignKey(
                name: "FK_STO_StoreDomains_STO_Stores_StoreId",
                schema: "store",
                table: "STO_StoreDomains");

            migrationBuilder.DropForeignKey(
                name: "FK_STO_StorefrontConfigs_STO_Stores_StoreId",
                schema: "store",
                table: "STO_StorefrontConfigs");

            migrationBuilder.DropForeignKey(
                name: "FK_STO_StoreQrs_STO_Branches_BranchId",
                schema: "store",
                table: "STO_StoreQrs");

            migrationBuilder.DropIndex(
                name: "IX_STO_BranchTables_SectionId",
                schema: "store",
                table: "STO_BranchTables");

            migrationBuilder.DropColumn(
                name: "ManualTransferEnabled",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_STO_Stores_TenantId_Id",
                schema: "store",
                table: "STO_Stores",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_STO_BranchSections_BranchId_Id",
                schema: "store",
                table: "STO_BranchSections",
                columns: new[] { "BranchId", "Id" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_STO_Branches_StoreId_Id",
                schema: "store",
                table: "STO_Branches",
                columns: new[] { "StoreId", "Id" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_STO_Branches_TenantId_Id",
                schema: "store",
                table: "STO_Branches",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_STO_StoreQrs_StoreId_BranchId",
                schema: "store",
                table: "STO_StoreQrs",
                columns: new[] { "StoreId", "BranchId" });

            migrationBuilder.CreateIndex(
                name: "IX_STO_StorefrontConfigs_TenantId_StoreId",
                schema: "store",
                table: "STO_StorefrontConfigs",
                columns: new[] { "TenantId", "StoreId" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_StorefrontConfigs_JsonLength",
                schema: "store",
                table: "STO_StorefrontConfigs",
                sql: "(\"DraftJson\" IS NULL OR length(\"DraftJson\") <= 65536) AND (\"PublishedJson\" IS NULL OR length(\"PublishedJson\") <= 65536)");

            migrationBuilder.CreateIndex(
                name: "IX_STO_StoreDomains_TenantId_StoreId",
                schema: "store",
                table: "STO_StoreDomains",
                columns: new[] { "TenantId", "StoreId" });

            migrationBuilder.CreateIndex(
                name: "IX_STO_Branches_TenantId_StoreId",
                schema: "store",
                table: "STO_Branches",
                columns: new[] { "TenantId", "StoreId" });

            migrationBuilder.AddForeignKey(
                name: "FK_STO_Branches_STO_Stores_TenantId_StoreId",
                schema: "store",
                table: "STO_Branches",
                columns: new[] { "TenantId", "StoreId" },
                principalSchema: "store",
                principalTable: "STO_Stores",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_STO_BranchTables_STO_BranchSections_BranchId_SectionId",
                schema: "store",
                table: "STO_BranchTables",
                columns: new[] { "BranchId", "SectionId" },
                principalSchema: "store",
                principalTable: "STO_BranchSections",
                principalColumns: new[] { "BranchId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_STO_StoreDomains_STO_Stores_TenantId_StoreId",
                schema: "store",
                table: "STO_StoreDomains",
                columns: new[] { "TenantId", "StoreId" },
                principalSchema: "store",
                principalTable: "STO_Stores",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_STO_StorefrontConfigs_STO_Stores_TenantId_StoreId",
                schema: "store",
                table: "STO_StorefrontConfigs",
                columns: new[] { "TenantId", "StoreId" },
                principalSchema: "store",
                principalTable: "STO_Stores",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_STO_StoreQrs_STO_Branches_StoreId_BranchId",
                schema: "store",
                table: "STO_StoreQrs",
                columns: new[] { "StoreId", "BranchId" },
                principalSchema: "store",
                principalTable: "STO_Branches",
                principalColumns: new[] { "StoreId", "Id" },
                onDelete: ReferentialAction.Restrict);

            // D-151: Urdu locale removed; existing rows move to en-PK.
            migrationBuilder.Sql(
                "UPDATE store.\"STO_Stores\" SET \"DefaultLocale\" = 'en-PK' " +
                "WHERE lower(\"DefaultLocale\") = 'ur-pk';");
            // C-A14: case-insensitive uniqueness backstops (expression
            // indexes, not EF-modeled). If legacy case-variant duplicates
            // exist this fails loudly rather than silently keeping both —
            // resolve duplicates, then re-run (see report/runbook).
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_STO_Branches_StoreId_LowerCode\" " +
                "ON store.\"STO_Branches\" (\"StoreId\", lower(\"Code\"));");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_STO_BranchSections_BranchId_LowerName\" " +
                "ON store.\"STO_BranchSections\" (\"BranchId\", lower(\"Name\"));");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_STO_BranchTables_BranchId_LowerName_Active\" " +
                "ON store.\"STO_BranchTables\" (\"BranchId\", lower(\"Name\")) WHERE \"IsActive\";");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS store.\"UX_STO_Branches_StoreId_LowerCode\";");
            migrationBuilder.Sql("DROP INDEX IF EXISTS store.\"UX_STO_BranchSections_BranchId_LowerName\";");
            migrationBuilder.Sql("DROP INDEX IF EXISTS store.\"UX_STO_BranchTables_BranchId_LowerName_Active\";");
            migrationBuilder.DropForeignKey(
                name: "FK_STO_Branches_STO_Stores_TenantId_StoreId",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropForeignKey(
                name: "FK_STO_BranchTables_STO_BranchSections_BranchId_SectionId",
                schema: "store",
                table: "STO_BranchTables");

            migrationBuilder.DropForeignKey(
                name: "FK_STO_StoreDomains_STO_Stores_TenantId_StoreId",
                schema: "store",
                table: "STO_StoreDomains");

            migrationBuilder.DropForeignKey(
                name: "FK_STO_StorefrontConfigs_STO_Stores_TenantId_StoreId",
                schema: "store",
                table: "STO_StorefrontConfigs");

            migrationBuilder.DropForeignKey(
                name: "FK_STO_StoreQrs_STO_Branches_StoreId_BranchId",
                schema: "store",
                table: "STO_StoreQrs");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_STO_Stores_TenantId_Id",
                schema: "store",
                table: "STO_Stores");

            migrationBuilder.DropIndex(
                name: "IX_STO_StoreQrs_StoreId_BranchId",
                schema: "store",
                table: "STO_StoreQrs");

            migrationBuilder.DropIndex(
                name: "IX_STO_StorefrontConfigs_TenantId_StoreId",
                schema: "store",
                table: "STO_StorefrontConfigs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_StorefrontConfigs_JsonLength",
                schema: "store",
                table: "STO_StorefrontConfigs");

            migrationBuilder.DropIndex(
                name: "IX_STO_StoreDomains_TenantId_StoreId",
                schema: "store",
                table: "STO_StoreDomains");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_STO_BranchSections_BranchId_Id",
                schema: "store",
                table: "STO_BranchSections");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_STO_Branches_StoreId_Id",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_STO_Branches_TenantId_Id",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropIndex(
                name: "IX_STO_Branches_TenantId_StoreId",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.AddColumn<bool>(
                name: "ManualTransferEnabled",
                schema: "store",
                table: "STO_Branches",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_STO_BranchTables_SectionId",
                schema: "store",
                table: "STO_BranchTables",
                column: "SectionId");

            migrationBuilder.AddForeignKey(
                name: "FK_STO_Branches_STO_Stores_StoreId",
                schema: "store",
                table: "STO_Branches",
                column: "StoreId",
                principalSchema: "store",
                principalTable: "STO_Stores",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_STO_BranchTables_STO_BranchSections_SectionId",
                schema: "store",
                table: "STO_BranchTables",
                column: "SectionId",
                principalSchema: "store",
                principalTable: "STO_BranchSections",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_STO_StoreDomains_STO_Stores_StoreId",
                schema: "store",
                table: "STO_StoreDomains",
                column: "StoreId",
                principalSchema: "store",
                principalTable: "STO_Stores",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_STO_StorefrontConfigs_STO_Stores_StoreId",
                schema: "store",
                table: "STO_StorefrontConfigs",
                column: "StoreId",
                principalSchema: "store",
                principalTable: "STO_Stores",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_STO_StoreQrs_STO_Branches_BranchId",
                schema: "store",
                table: "STO_StoreQrs",
                column: "BranchId",
                principalSchema: "store",
                principalTable: "STO_Branches",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
