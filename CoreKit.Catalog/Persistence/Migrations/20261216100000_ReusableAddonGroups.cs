using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Catalog.Persistence.Migrations
{
    /// <summary>
    /// Reusable add-on groups + branch choice prices (Complete Menu
    /// Builder, owner directive 2026-12-16). A modifier group becomes a
    /// store-level row (TenantId/StoreId backfilled from its origin
    /// product) assigned to foods through CAT_ProductModifierGroups —
    /// one assignment row is backfilled per existing group, so every
    /// food keeps exactly the groups it had. ProductId stays as the
    /// origin leg only (nullable, SET NULL). The old unique
    /// (ProductId, Name) — modeled index and SQL-only lower(Name)
    /// backstop alike — becomes a non-unique (StoreId, Name): legacy
    /// duplicate names across foods must survive the migration, and the
    /// service refuses NEW duplicates. CAT_BranchModifierOverrides
    /// carries the per-branch price of one choice.
    /// RLS: CAT_ModifierGroups moves from child-via-product to the
    /// direct tenant template; CAT_Modifiers re-chains through the
    /// group's own TenantId; the two new tables get child policies in
    /// this same migration (startup inventory: catalog 14 -> 16
    /// policied tables, total 66 -> 68). Policies are not EF-modeled.
    /// Down is lossy by nature: assignments beyond the origin food and
    /// branch choice prices are dropped, and it fails if store-level
    /// groups with no origin food (or duplicate names on one food)
    /// exist — resolve those before rolling back.
    /// </summary>
    public partial class ReusableAddonGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // FORCE RLS on CAT_ModifierGroups/CAT_Products hides existing
            // rows from the backfill UPDATE and assignment INSERT below
            // when the migration connection carries no tenant/system
            // setting — TenantId then stays NULL and SET NOT NULL aborts
            // (verified on the dev DB: 1 group, 0 rows updated).
            migrationBuilder.Sql("SET app.is_system = 'true';");

            migrationBuilder.DropForeignKey(
                name: "FK_CAT_ModifierGroups_CAT_Products_ProductId",
                schema: "catalog",
                table: "CAT_ModifierGroups");

            migrationBuilder.DropIndex(
                name: "IX_CAT_ModifierGroups_ProductId_DisplayOrder",
                schema: "catalog",
                table: "CAT_ModifierGroups");

            migrationBuilder.DropIndex(
                name: "IX_CAT_ModifierGroups_ProductId_Name",
                schema: "catalog",
                table: "CAT_ModifierGroups");

            // The SQL-only case-insensitive backstop from
            // 20261212051512_AuditRound2Catalog (not EF-modeled, so the
            // snapshot cannot see it): it must go with the modeled unique
            // index, or a rename onto a name another food's group carries
            // still violates it at save (review M-1).
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS catalog.\"UX_CAT_ModifierGroups_ProductId_LowerName\";");

            migrationBuilder.AddColumn<Guid>(
                name: "StoreId",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TenantId",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                type: "uuid",
                nullable: true);

            // Backfill from the origin product every existing group has.
            migrationBuilder.Sql(
                "UPDATE catalog.\"CAT_ModifierGroups\" g\n" +
                "SET \"TenantId\" = p.\"TenantId\", \"StoreId\" = p.\"StoreId\"\n" +
                "FROM catalog.\"CAT_Products\" p\n" +
                "WHERE p.\"Id\" = g.\"ProductId\";");

            migrationBuilder.AlterColumn<Guid>(
                name: "TenantId",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "StoreId",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "ProductId",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.CreateTable(
                name: "CAT_ProductModifierGroups",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                    DisplayOrder = table.Column<int>(type: "integer", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_ProductModifierGroups", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CAT_ProductModifierGroups_CAT_ModifierGroups_GroupId",
                        column: x => x.GroupId,
                        principalSchema: "catalog",
                        principalTable: "CAT_ModifierGroups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CAT_ProductModifierGroups_CAT_Products_ProductId",
                        column: x => x.ProductId,
                        principalSchema: "catalog",
                        principalTable: "CAT_Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CAT_BranchModifierOverrides",
                schema: "catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ModifierId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    PriceDelta = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CAT_BranchModifierOverrides", x => x.Id);
                    table.CheckConstraint("CK_CAT_BranchModifierOverrides_PriceDelta", "CAST(\"PriceDelta\" AS NUMERIC) >= 0");
                    table.ForeignKey(
                        name: "FK_CAT_BranchModifierOverrides_CAT_Modifiers_ModifierId",
                        column: x => x.ModifierId,
                        principalSchema: "catalog",
                        principalTable: "CAT_Modifiers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // One assignment per existing group, to its origin food.
            migrationBuilder.Sql(
                "INSERT INTO catalog.\"CAT_ProductModifierGroups\"\n" +
                "  (\"Id\", \"ProductId\", \"GroupId\", \"DisplayOrder\", \"CreatedAtUtc\", \"CreatedBy\", \"ConcurrencyStamp\")\n" +
                "SELECT gen_random_uuid(), g.\"ProductId\", g.\"Id\", g.\"DisplayOrder\",\n" +
                "       g.\"CreatedAtUtc\", g.\"CreatedBy\", gen_random_uuid()\n" +
                "FROM catalog.\"CAT_ModifierGroups\" g\n" +
                "WHERE g.\"ProductId\" IS NOT NULL;");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_BranchModifierOverrides_BranchId",
                schema: "catalog",
                table: "CAT_BranchModifierOverrides",
                column: "BranchId");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_BranchModifierOverrides_ModifierId_BranchId",
                schema: "catalog",
                table: "CAT_BranchModifierOverrides",
                columns: new[] { "ModifierId", "BranchId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ModifierGroups_ProductId",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                column: "ProductId");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ModifierGroups_StoreId_DisplayOrder",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                columns: new[] { "StoreId", "DisplayOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ModifierGroups_StoreId_Name",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                columns: new[] { "StoreId", "Name" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ModifierGroups_TenantId_StoreId",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                columns: new[] { "TenantId", "StoreId" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ProductModifierGroups_GroupId",
                schema: "catalog",
                table: "CAT_ProductModifierGroups",
                column: "GroupId");

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ProductModifierGroups_ProductId_DisplayOrder",
                schema: "catalog",
                table: "CAT_ProductModifierGroups",
                columns: new[] { "ProductId", "DisplayOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ProductModifierGroups_ProductId_GroupId",
                schema: "catalog",
                table: "CAT_ProductModifierGroups",
                columns: new[] { "ProductId", "GroupId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_CAT_ModifierGroups_CAT_Products_ProductId",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                column: "ProductId",
                principalSchema: "catalog",
                principalTable: "CAT_Products",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            // RLS: groups become direct tenant rows; choices chain
            // through the group's TenantId; the two new tables are
            // policied from birth.
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_ModifierGroups\";");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_ModifierGroups\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_Modifiers\";");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_Modifiers\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_ModifierGroups\" g\n" +
                "      WHERE g.\"Id\" = \"GroupId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR g.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_ModifierGroups\" g\n" +
                "      WHERE g.\"Id\" = \"GroupId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR g.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ProductModifierGroups\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ProductModifierGroups\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_ProductModifierGroups\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Products\" p\n" +
                "      WHERE p.\"Id\" = \"ProductId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Products\" p\n" +
                "      WHERE p.\"Id\" = \"ProductId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchModifierOverrides\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchModifierOverrides\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_BranchModifierOverrides\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Modifiers\" m\n" +
                "      JOIN catalog.\"CAT_ModifierGroups\" g ON g.\"Id\" = m.\"GroupId\"\n" +
                "      WHERE m.\"Id\" = \"ModifierId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR g.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Modifiers\" m\n" +
                "      JOIN catalog.\"CAT_ModifierGroups\" g ON g.\"Id\" = m.\"GroupId\"\n" +
                "      WHERE m.\"Id\" = \"ModifierId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR g.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_BranchModifierOverrides\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchModifierOverrides\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_BranchModifierOverrides\" DISABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_ProductModifierGroups\";");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ProductModifierGroups\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE catalog.\"CAT_ProductModifierGroups\" DISABLE ROW LEVEL SECURITY;");

            // Restore the child-via-product policies.
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_Modifiers\";");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_Modifiers\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_ModifierGroups\" m\n" +
                "      JOIN catalog.\"CAT_Products\" t ON t.\"Id\" = m.\"ProductId\"\n" +
                "      WHERE m.\"Id\" = \"GroupId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR t.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_ModifierGroups\" m\n" +
                "      JOIN catalog.\"CAT_Products\" t ON t.\"Id\" = m.\"ProductId\"\n" +
                "      WHERE m.\"Id\" = \"GroupId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR t.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON catalog.\"CAT_ModifierGroups\";");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON catalog.\"CAT_ModifierGroups\"\n" +
                "  FOR ALL\n" +
                "  USING (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Products\" p\n" +
                "      WHERE p.\"Id\" = \"ProductId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ))\n" +
                "  WITH CHECK (EXISTS (\n" +
                "      SELECT 1 FROM catalog.\"CAT_Products\" p\n" +
                "      WHERE p.\"Id\" = \"ProductId\"\n" +
                "        AND (current_setting('app.is_system', true) = 'true'\n" +
                "             OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "             OR p.\"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "    ));");

            migrationBuilder.DropTable(
                name: "CAT_BranchModifierOverrides",
                schema: "catalog");

            migrationBuilder.DropTable(
                name: "CAT_ProductModifierGroups",
                schema: "catalog");

            migrationBuilder.DropForeignKey(
                name: "FK_CAT_ModifierGroups_CAT_Products_ProductId",
                schema: "catalog",
                table: "CAT_ModifierGroups");

            migrationBuilder.DropIndex(
                name: "IX_CAT_ModifierGroups_ProductId",
                schema: "catalog",
                table: "CAT_ModifierGroups");

            migrationBuilder.DropIndex(
                name: "IX_CAT_ModifierGroups_StoreId_DisplayOrder",
                schema: "catalog",
                table: "CAT_ModifierGroups");

            migrationBuilder.DropIndex(
                name: "IX_CAT_ModifierGroups_StoreId_Name",
                schema: "catalog",
                table: "CAT_ModifierGroups");

            migrationBuilder.DropIndex(
                name: "IX_CAT_ModifierGroups_TenantId_StoreId",
                schema: "catalog",
                table: "CAT_ModifierGroups");

            migrationBuilder.DropColumn(
                name: "StoreId",
                schema: "catalog",
                table: "CAT_ModifierGroups");

            migrationBuilder.DropColumn(
                name: "TenantId",
                schema: "catalog",
                table: "CAT_ModifierGroups");

            migrationBuilder.AlterColumn<Guid>(
                name: "ProductId",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ModifierGroups_ProductId_DisplayOrder",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                columns: new[] { "ProductId", "DisplayOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_CAT_ModifierGroups_ProductId_Name",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                columns: new[] { "ProductId", "Name" },
                unique: true);

            // Restore the SQL-only case-insensitive backstop dropped in
            // Up, exactly as 20261212051512_AuditRound2Catalog created it.
            // Like the modeled unique index above, this fails when
            // duplicate names on one food exist (documented Down loss).
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_CAT_ModifierGroups_ProductId_LowerName\" " +
                "ON catalog.\"CAT_ModifierGroups\" (\"ProductId\", lower(\"Name\"));");

            migrationBuilder.AddForeignKey(
                name: "FK_CAT_ModifierGroups_CAT_Products_ProductId",
                schema: "catalog",
                table: "CAT_ModifierGroups",
                column: "ProductId",
                principalSchema: "catalog",
                principalTable: "CAT_Products",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
