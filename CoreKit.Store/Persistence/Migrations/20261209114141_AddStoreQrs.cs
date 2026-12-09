using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStoreQrs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "STO_StoreQrs",
                schema: "store",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: true),
                    Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    RevokedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevocationReason = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_STO_StoreQrs", x => x.Id);
                    table.CheckConstraint("CK_STO_StoreQrs_Scope", "\"Scope\" IN ('Store','Branch')");
                    table.CheckConstraint("CK_STO_StoreQrs_ScopePairing", "(\"Scope\" = 'Store' AND \"BranchId\" IS NULL) OR (\"Scope\" = 'Branch' AND \"BranchId\" IS NOT NULL)");
                    table.CheckConstraint("CK_STO_StoreQrs_Status", "\"Status\" IN ('Active','Revoked')");
                    table.CheckConstraint("CK_STO_StoreQrs_TokenHashLength", "length(\"TokenHash\") = 64");
                    table.ForeignKey(
                        name: "FK_STO_StoreQrs_STO_Branches_BranchId",
                        column: x => x.BranchId,
                        principalSchema: "store",
                        principalTable: "STO_Branches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_STO_StoreQrs_STO_Stores_StoreId",
                        column: x => x.StoreId,
                        principalSchema: "store",
                        principalTable: "STO_Stores",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_STO_StoreQrs_BranchId",
                schema: "store",
                table: "STO_StoreQrs",
                column: "BranchId",
                unique: true,
                filter: "\"Scope\" = 'Branch' AND \"Status\" = 'Active'");

            migrationBuilder.CreateIndex(
                name: "IX_STO_StoreQrs_StoreId",
                schema: "store",
                table: "STO_StoreQrs",
                column: "StoreId",
                unique: true,
                filter: "\"Scope\" = 'Store' AND \"Status\" = 'Active'");

            migrationBuilder.CreateIndex(
                name: "IX_STO_StoreQrs_TokenHash",
                schema: "store",
                table: "STO_StoreQrs",
                column: "TokenHash",
                unique: true);

            // RLS policy for the new table (A-02, D-134; the
            // module-owns-its-policies rule, the AddCustomers precedent):
            // STO_StoreQrs is classification (b) child via parent — its
            // policy is the EXISTS-over-parent shape (template (c)) over
            // STO_Stores via the always-present StoreId. This takes the
            // forced-RLS total 51 → 52. Runtime stays gated by
            // Access:Rls:Enabled (default false), exactly as the other
            // policy migrations. Policies are not EF-modeled, so the model
            // snapshot does not change for this part. PostgreSQL-only,
            // guarded by the provider name (the SQLite test harness builds
            // schema via EnsureCreated and must never execute it); Down
            // drops the policy before the table.
            if (migrationBuilder.ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreQrs\" ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreQrs\" FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql("""
                    CREATE POLICY tenant_isolation ON store."STO_StoreQrs"
                      FOR ALL
                      USING (EXISTS (
                    SELECT 1 FROM store."STO_Stores" p
                    WHERE p."Id" = "StoreId"
                    AND (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true'
                    OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                    ))
                      WITH CHECK (EXISTS (
                    SELECT 1 FROM store."STO_Stores" p
                    WHERE p."Id" = "StoreId"
                    AND (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true'
                    OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                    ));
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The raw SQL below is PostgreSQL-only, exactly as in Up:
            // guard it behind the provider name so a non-PostgreSQL
            // provider (the SQLite test harness) never executes it.
            if (migrationBuilder.ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON store.\"STO_StoreQrs\";");
                migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreQrs\" NO FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreQrs\" DISABLE ROW LEVEL SECURITY;");
            }

            migrationBuilder.DropTable(
                name: "STO_StoreQrs",
                schema: "store");
        }
    }
}
