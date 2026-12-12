using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Tenant.Migrations
{
    /// <inheritdoc />
    public partial class AuditRound2Tenant : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TENANT_Tenants_NormalizedName",
                schema: "tenant",
                table: "TENANT_Tenants");

            migrationBuilder.CreateIndex(
                name: "IX_TENANT_Tenants_NormalizedName",
                schema: "tenant",
                table: "TENANT_Tenants",
                column: "NormalizedName");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TENANT_Tenants_NormalizedName",
                schema: "tenant",
                table: "TENANT_Tenants");

            migrationBuilder.CreateIndex(
                name: "IX_TENANT_Tenants_NormalizedName",
                schema: "tenant",
                table: "TENANT_Tenants",
                column: "NormalizedName",
                unique: true);
        }
    }
}
