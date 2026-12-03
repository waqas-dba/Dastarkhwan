using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Tenant.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantNormalizedName : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "NormalizedName",
                schema: "tenant",
                table: "TENANT_Tenants",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            // Backfill existing tenants with the same normalization the service applies
            // (trimmed, upper-invariant) so the unique index can be created safely.
            migrationBuilder.Sql(
                "UPDATE tenant.\"TENANT_Tenants\" " +
                "SET \"NormalizedName\" = UPPER(TRIM(\"Name\")) " +
                "WHERE \"NormalizedName\" IS NULL;");

            migrationBuilder.CreateIndex(
                name: "IX_TENANT_Tenants_NormalizedName",
                schema: "tenant",
                table: "TENANT_Tenants",
                column: "NormalizedName",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TENANT_Tenants_NormalizedName",
                schema: "tenant",
                table: "TENANT_Tenants");

            migrationBuilder.DropColumn(
                name: "NormalizedName",
                schema: "tenant",
                table: "TENANT_Tenants");
        }
    }
}
