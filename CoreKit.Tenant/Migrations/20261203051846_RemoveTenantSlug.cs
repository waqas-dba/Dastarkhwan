using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Tenant.Migrations
{
    /// <inheritdoc />
    public partial class RemoveTenantSlug : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_TENANT_Tenants_Slug",
                schema: "tenant",
                table: "TENANT_Tenants");

            migrationBuilder.DropColumn(
                name: "Slug",
                schema: "tenant",
                table: "TENANT_Tenants");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Slug",
                schema: "tenant",
                table: "TENANT_Tenants",
                type: "character varying(63)",
                maxLength: 63,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "UX_TENANT_Tenants_Slug",
                schema: "tenant",
                table: "TENANT_Tenants",
                column: "Slug",
                unique: true);
        }
    }
}
