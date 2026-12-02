using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Access.Migrations
{
    /// <inheritdoc />
    public partial class AccessModelSyncPending : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_CacheInvalidations_ScopeType_ScopeId_OccurredAt",
                schema: "access",
                table: "CacheInvalidations",
                columns: new[] { "ScopeType", "ScopeId", "OccurredAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CacheInvalidations_ScopeType_ScopeId_OccurredAt",
                schema: "access",
                table: "CacheInvalidations");
        }
    }
}
