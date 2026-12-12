using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Access.Migrations
{
    /// <inheritdoc />
    public partial class BranchScopeAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddCheckConstraint(
                name: "CK_ACCESS_Roles_ScopeType",
                schema: "access",
                table: "ACCESS_Roles",
                sql: "\"ScopeType\" IN ('tenant', 'platform', 'branch')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ACCESS_Assignments_ScopeType",
                schema: "access",
                table: "ACCESS_Assignments",
                sql: "\"ScopeType\" IN ('tenant', 'platform', 'branch')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ACCESS_Roles_ScopeType",
                schema: "access",
                table: "ACCESS_Roles");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ACCESS_Assignments_ScopeType",
                schema: "access",
                table: "ACCESS_Assignments");
        }
    }
}
