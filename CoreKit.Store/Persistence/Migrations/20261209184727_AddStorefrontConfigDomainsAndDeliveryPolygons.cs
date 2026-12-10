using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Store.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStorefrontConfigDomainsAndDeliveryPolygons : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Hand-corrected default (the scaffold emitted ""): existing
            // branches must land on 'radius' — the D-118 behaviour — and
            // "" would violate the CK_STO_Branches_DeliveryAreaType check
            // added below on the very rows this column backfills.
            migrationBuilder.AddColumn<string>(
                name: "DeliveryAreaType",
                schema: "store",
                table: "STO_Branches",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "radius");

            migrationBuilder.AddColumn<string>(
                name: "DeliveryPolygonJson",
                schema: "store",
                table: "STO_Branches",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "STO_StoreDomains",
                schema: "store",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    Host = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    VerificationTokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    IsPrimary = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    VerifiedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_STO_StoreDomains", x => x.Id);
                    table.CheckConstraint("CK_STO_StoreDomains_Status", "\"Status\" IN ('Pending','Verified','Active')");
                    table.CheckConstraint("CK_STO_StoreDomains_TokenHashLength", "length(\"VerificationTokenHash\") = 64");
                    table.ForeignKey(
                        name: "FK_STO_StoreDomains_STO_Stores_StoreId",
                        column: x => x.StoreId,
                        principalSchema: "store",
                        principalTable: "STO_Stores",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "STO_StorefrontConfigs",
                schema: "store",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    DraftJson = table.Column<string>(type: "text", nullable: true),
                    PublishedJson = table.Column<string>(type: "text", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_STO_StorefrontConfigs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_STO_StorefrontConfigs_STO_Stores_StoreId",
                        column: x => x.StoreId,
                        principalSchema: "store",
                        principalTable: "STO_Stores",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_STO_Branches_DeliveryAreaType",
                schema: "store",
                table: "STO_Branches",
                sql: "\"DeliveryAreaType\" IN ('radius','polygon')");

            migrationBuilder.CreateIndex(
                name: "IX_STO_StoreDomains_Host",
                schema: "store",
                table: "STO_StoreDomains",
                column: "Host",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_STO_StoreDomains_StoreId",
                schema: "store",
                table: "STO_StoreDomains",
                column: "StoreId",
                unique: true,
                filter: "\"IsPrimary\"");

            migrationBuilder.CreateIndex(
                name: "IX_STO_StoreDomains_TenantId",
                schema: "store",
                table: "STO_StoreDomains",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_STO_StorefrontConfigs_StoreId",
                schema: "store",
                table: "STO_StorefrontConfigs",
                column: "StoreId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_STO_StorefrontConfigs_TenantId",
                schema: "store",
                table: "STO_StorefrontConfigs",
                column: "TenantId");

            // RLS policies for the two new tables (completion program
            // A5a/A5b; the module-owns-its-policies rule, the AddStoreQrs
            // precedent): both STO_StorefrontConfigs and STO_StoreDomains
            // are classification (a) tenant-direct (each carries its own
            // TenantId, denormalized like STO_Branches), so their
            // policies are the tenant-direct template (the ORD_Customers
            // shape). This takes the forced-RLS total 52 → 54. Runtime
            // stays gated by Access:Rls:Enabled (default false), exactly
            // as the other policy migrations; anonymous domain resolution
            // and the platform read run in the RLS system scope, which
            // the template's is_system leg admits. Policies are not
            // EF-modeled, so the model snapshot does not change for this
            // part. PostgreSQL-only, guarded by the provider name (the
            // SQLite test harness builds schema via EnsureCreated and
            // must never execute it); Down drops the policies first.
            if (migrationBuilder.ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                migrationBuilder.Sql("ALTER TABLE store.\"STO_StorefrontConfigs\" ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql("ALTER TABLE store.\"STO_StorefrontConfigs\" FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql("""
                    CREATE POLICY tenant_isolation ON store."STO_StorefrontConfigs"
                      FOR ALL
                      USING (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true'
                    OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                      WITH CHECK (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true'
                    OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                    """);
                migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreDomains\" ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreDomains\" FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql("""
                    CREATE POLICY tenant_isolation ON store."STO_StoreDomains"
                      FOR ALL
                      USING (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true'
                    OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                      WITH CHECK (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true'
                    OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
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
                migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON store.\"STO_StoreDomains\";");
                migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreDomains\" NO FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql("ALTER TABLE store.\"STO_StoreDomains\" DISABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON store.\"STO_StorefrontConfigs\";");
                migrationBuilder.Sql("ALTER TABLE store.\"STO_StorefrontConfigs\" NO FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql("ALTER TABLE store.\"STO_StorefrontConfigs\" DISABLE ROW LEVEL SECURITY;");
            }

            migrationBuilder.DropTable(
                name: "STO_StoreDomains",
                schema: "store");

            migrationBuilder.DropTable(
                name: "STO_StorefrontConfigs",
                schema: "store");

            migrationBuilder.DropCheckConstraint(
                name: "CK_STO_Branches_DeliveryAreaType",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropColumn(
                name: "DeliveryAreaType",
                schema: "store",
                table: "STO_Branches");

            migrationBuilder.DropColumn(
                name: "DeliveryPolygonJson",
                schema: "store",
                table: "STO_Branches");
        }
    }
}
