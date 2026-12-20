using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStoreCustomerPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "STO_CustomerPolicies",
                schema: "store",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    DraftContent = table.Column<string>(type: "character varying(40000)", maxLength: 40000, nullable: true),
                    DraftUpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DraftUpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_STO_CustomerPolicies", x => x.Id);
                    table.UniqueConstraint("AK_STO_CustomerPolicies_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_STO_CustomerPolicies_DraftLength", "\"DraftContent\" IS NULL OR length(\"DraftContent\") <= 40000");
                    table.ForeignKey(
                        name: "FK_STO_CustomerPolicies_STO_Stores_TenantId_StoreId",
                        columns: x => new { x.TenantId, x.StoreId },
                        principalSchema: "store",
                        principalTable: "STO_Stores",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "STO_CustomerPolicyVersions",
                schema: "store",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    PolicyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Content = table.Column<string>(type: "character varying(40000)", maxLength: 40000, nullable: false),
                    ContentSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PublishedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PublishedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_STO_CustomerPolicyVersions", x => x.Id);
                    table.CheckConstraint("CK_STO_CustomerPolicyVersions_ContentLength", "length(\"Content\") BETWEEN 1 AND 40000");
                    table.ForeignKey(
                        name: "FK_STO_CustomerPolicyVersions_STO_CustomerPolicies_TenantId_Po~",
                        columns: x => new { x.TenantId, x.PolicyId },
                        principalSchema: "store",
                        principalTable: "STO_CustomerPolicies",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_STO_CustomerPolicyVersions_STO_Stores_TenantId_StoreId",
                        columns: x => new { x.TenantId, x.StoreId },
                        principalSchema: "store",
                        principalTable: "STO_Stores",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_STO_CustomerPolicies_StoreId_Kind",
                schema: "store",
                table: "STO_CustomerPolicies",
                columns: new[] { "StoreId", "Kind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_STO_CustomerPolicies_TenantId",
                schema: "store",
                table: "STO_CustomerPolicies",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_STO_CustomerPolicies_TenantId_StoreId",
                schema: "store",
                table: "STO_CustomerPolicies",
                columns: new[] { "TenantId", "StoreId" });

            migrationBuilder.CreateIndex(
                name: "IX_STO_CustomerPolicyVersions_StoreId_Kind_Version",
                schema: "store",
                table: "STO_CustomerPolicyVersions",
                columns: new[] { "StoreId", "Kind", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_STO_CustomerPolicyVersions_TenantId",
                schema: "store",
                table: "STO_CustomerPolicyVersions",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_STO_CustomerPolicyVersions_TenantId_PolicyId",
                schema: "store",
                table: "STO_CustomerPolicyVersions",
                columns: new[] { "TenantId", "PolicyId" });

            migrationBuilder.CreateIndex(
                name: "IX_STO_CustomerPolicyVersions_TenantId_StoreId",
                schema: "store",
                table: "STO_CustomerPolicyVersions",
                columns: new[] { "TenantId", "StoreId" });

            migrationBuilder.Sql("ALTER TABLE store.\"STO_CustomerPolicies\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_CustomerPolicies\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_CustomerPolicyVersions\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE store.\"STO_CustomerPolicyVersions\" FORCE ROW LEVEL SECURITY;");
            foreach (var table in new[] { "STO_CustomerPolicies", "STO_CustomerPolicyVersions" })
            {
                migrationBuilder.Sql(
                    $"CREATE POLICY tenant_isolation ON store.\"{table}\" FOR ALL " +
                    "USING (current_setting('app.is_system', true) = 'true' " +
                    "OR current_setting('app.is_platform_admin', true) = 'true' " +
                    "OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid) " +
                    "WITH CHECK (current_setting('app.is_system', true) = 'true' " +
                    "OR current_setting('app.is_platform_admin', true) = 'true' " +
                    "OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            }
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON store.""STO_CustomerPolicies"" TO dastarkhwan_app';
        EXECUTE 'GRANT SELECT, INSERT, DELETE ON store.""STO_CustomerPolicyVersions"" TO dastarkhwan_app';
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "STO_CustomerPolicyVersions",
                schema: "store");

            migrationBuilder.DropTable(
                name: "STO_CustomerPolicies",
                schema: "store");
        }
    }
}
