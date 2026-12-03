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
                nullable: true);

            // Tenant slugs were intentionally removed, so the original values cannot be restored.
            // Generate unique placeholders from each stable tenant ID to make downgrade safe for
            // databases containing more than one tenant.
            migrationBuilder.Sql(
                "UPDATE tenant.\"TENANT_Tenants\" " +
                "SET \"Slug\" = 'tenant-' || REPLACE(\"Id\"::text, '-', '') " +
                "WHERE \"Slug\" IS NULL;");

            migrationBuilder.AlterColumn<string>(
                name: "Slug",
                schema: "tenant",
                table: "TENANT_Tenants",
                type: "character varying(63)",
                maxLength: 63,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(63)",
                oldMaxLength: 63,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_TENANT_Tenants_Slug",
                schema: "tenant",
                table: "TENANT_Tenants",
                column: "Slug",
                unique: true);
        }
    }
}
