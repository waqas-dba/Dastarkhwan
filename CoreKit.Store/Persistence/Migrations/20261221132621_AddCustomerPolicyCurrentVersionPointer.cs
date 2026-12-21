using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomerPolicyCurrentVersionPointer : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CurrentVersionId",
                schema: "store",
                table: "STO_CustomerPolicies",
                type: "uuid",
                nullable: true);

            // Backfill the publication pointer from the pre-pointer truth:
            // the latest published version per policy was the public one.
            // Policies with no versions keep a null pointer (unpublished).
            // NOTE (coordinator): this migration was authored on the
            // pre-customization snapshot; apply AFTER the customization
            // lane's Store migration and regenerate the snapshot if the
            // two migrations are re-sequenced.
            migrationBuilder.Sql(@"
UPDATE store.""STO_CustomerPolicies"" AS p
SET ""CurrentVersionId"" = v.""Id""
FROM store.""STO_CustomerPolicyVersions"" AS v
WHERE v.""PolicyId"" = p.""Id""
  AND v.""Version"" = (
      SELECT MAX(v2.""Version"")
      FROM store.""STO_CustomerPolicyVersions"" AS v2
      WHERE v2.""PolicyId"" = p.""Id"");");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_STO_CustomerPolicyVersions_TenantId_Id",
                schema: "store",
                table: "STO_CustomerPolicyVersions",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_CustomerPolicyVersions_ContentSha256Hex",
                schema: "store",
                table: "STO_CustomerPolicyVersions",
                sql: "length(\"ContentSha256\") = 64 AND trim(\"ContentSha256\", '0123456789abcdef') = ''");

            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_CustomerPolicyVersions_VersionPositive",
                schema: "store",
                table: "STO_CustomerPolicyVersions",
                sql: "\"Version\" > 0");

            migrationBuilder.CreateIndex(
                name: "IX_STO_CustomerPolicies_TenantId_CurrentVersionId",
                schema: "store",
                table: "STO_CustomerPolicies",
                columns: new[] { "TenantId", "CurrentVersionId" });

            migrationBuilder.AddForeignKey(
                name: "FK_STO_CustomerPolicies_STO_CustomerPolicyVersions_TenantId_Cu~",
                schema: "store",
                table: "STO_CustomerPolicies",
                columns: new[] { "TenantId", "CurrentVersionId" },
                principalSchema: "store",
                principalTable: "STO_CustomerPolicyVersions",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_STO_CustomerPolicies_STO_CustomerPolicyVersions_TenantId_Cu~",
                schema: "store",
                table: "STO_CustomerPolicies");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_STO_CustomerPolicyVersions_TenantId_Id",
                schema: "store",
                table: "STO_CustomerPolicyVersions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_CustomerPolicyVersions_ContentSha256Hex",
                schema: "store",
                table: "STO_CustomerPolicyVersions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_CustomerPolicyVersions_VersionPositive",
                schema: "store",
                table: "STO_CustomerPolicyVersions");

            migrationBuilder.DropIndex(
                name: "IX_STO_CustomerPolicies_TenantId_CurrentVersionId",
                schema: "store",
                table: "STO_CustomerPolicies");

            migrationBuilder.DropColumn(
                name: "CurrentVersionId",
                schema: "store",
                table: "STO_CustomerPolicies");
        }
    }
}
