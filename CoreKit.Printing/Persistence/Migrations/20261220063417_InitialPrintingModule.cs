using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Printing.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialPrintingModule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "printing");

            migrationBuilder.CreateTable(
                name: "PRN_BranchPrintSettings",
                schema: "printing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReceiptPrintingEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    KitchenPrintingEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    ShowLogoOnReceipt = table.Column<bool>(type: "boolean", nullable: false),
                    ReceiptFooterText = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PRN_BranchPrintSettings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PRN_PrintingAuditLogs",
                schema: "printing",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: true),
                    Operation = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    EntityType = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    EntityId = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PRN_PrintingAuditLogs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PRN_BranchPrintSettings_TenantId_BranchId",
                schema: "printing",
                table: "PRN_BranchPrintSettings",
                columns: new[] { "TenantId", "BranchId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PRN_PrintingAuditLogs_TenantId_OccurredAtUtc",
                schema: "printing",
                table: "PRN_PrintingAuditLogs",
                columns: new[] { "TenantId", "OccurredAtUtc" });
            // ---- RLS (D-033 pattern): tenant_isolation on both printing
            // tables (both carry TenantId). Policies are not EF-modeled.
            foreach (var table in new[] { "PRN_BranchPrintSettings", "PRN_PrintingAuditLogs" })
            {
                migrationBuilder.Sql($"ALTER TABLE printing.\"{table}\" ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"ALTER TABLE printing.\"{table}\" FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"CREATE POLICY tenant_isolation ON printing.\"{table}\"\n" +
                    "  FOR ALL\n" +
                    "  USING (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                    "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                    "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                    "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                    "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            }

            // App-role grants when the runtime role already exists (the
            // create-app-role.sql script remains the authority on
            // activation day; this keeps a pre-created role working).
            // Audit logs are append-only for the runtime role.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT USAGE ON SCHEMA printing TO dastarkhwan_app';
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA printing TO dastarkhwan_app';
        EXECUTE 'REVOKE UPDATE, DELETE ON printing.""PRN_PrintingAuditLogs"" FROM dastarkhwan_app';
    END IF;
END
$$;");

            // The tables above were just put under FORCE RLS and the
            // Store source table already is; with no tenant GUC the
            // backfill INSERT...SELECT would be refused / read zero
            // rows under the runtime role. Enter system scope for this
            // migration transaction before the backfill (the policies'
            // app.is_system leg admits it on both sides).
            migrationBuilder.Sql("SET LOCAL app.is_system = 'true';");

            // ---- Backfill from the pre-extraction Store columns
            // (D-172 branch print policy). APPLY ORDER IS LOAD-BEARING:
            // this Printing migration runs BEFORE the Store
            // drop-columns migration, so the old columns still exist
            // here. Guarded so every state migrates cleanly: a fresh
            // database (no store table yet), a database where
            // 20261219181624_AddBranchPrintSettings was never applied
            // (no columns — nothing configured, nothing to carry), and
            // one where it was applied and configured. Only branches
            // with NON-DEFAULT values get a row (no row = defaults);
            // ON CONFLICT DO NOTHING makes a re-run safe and never
            // overwrites a row the new module already wrote.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF to_regclass('store.""STO_Branches""') IS NOT NULL
       AND EXISTS (SELECT 1 FROM information_schema.columns
                   WHERE table_schema = 'store' AND table_name = 'STO_Branches'
                     AND column_name = 'ReceiptPrintingEnabled') THEN
        EXECUTE $bf$
            INSERT INTO printing.""PRN_BranchPrintSettings""
                (""Id"", ""TenantId"", ""BranchId"", ""ReceiptPrintingEnabled"",
                 ""KitchenPrintingEnabled"", ""ShowLogoOnReceipt"", ""ReceiptFooterText"",
                 ""CreatedAtUtc"", ""UpdatedAtUtc"", ""ConcurrencyStamp"")
            SELECT gen_random_uuid(), b.""TenantId"", b.""Id"",
                   b.""ReceiptPrintingEnabled"", b.""KitchenPrintingEnabled"",
                   b.""ShowLogoOnReceipt"", b.""ReceiptFooterText"",
                   b.""CreatedAtUtc"", b.""UpdatedAtUtc"", gen_random_uuid()
            FROM store.""STO_Branches"" b
            WHERE NOT b.""ReceiptPrintingEnabled""
               OR NOT b.""KitchenPrintingEnabled""
               OR NOT b.""ShowLogoOnReceipt""
               OR (b.""ReceiptFooterText"" IS NOT NULL AND btrim(b.""ReceiptFooterText"") <> '')
            ON CONFLICT (""TenantId"", ""BranchId"") DO NOTHING
        $bf$;
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Destructive: branch print policy lives only here after
            // the Store drop-columns migration; rolling back past this
            // migration loses configured values (restore from backup).
            migrationBuilder.DropTable(
                name: "PRN_BranchPrintSettings",
                schema: "printing");

            migrationBuilder.DropTable(
                name: "PRN_PrintingAuditLogs",
                schema: "printing");
        }
    }
}
