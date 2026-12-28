using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCommissionTrialBillingCt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_SUB_CommissionStatements_Kind",
                schema: "subscription",
                table: "SUB_CommissionStatements");

            migrationBuilder.AddColumn<decimal>(
                name: "NonTrialGrossCommission",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "StatementNumber",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "TrialGrossCommission",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<bool>(
                name: "IsTrialAtCompletion",
                schema: "subscription",
                table: "SUB_CommissionExceptions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SubscriptionStatusAtCompletion",
                schema: "subscription",
                table: "SUB_CommissionExceptions",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CalcVersion",
                schema: "subscription",
                table: "SUB_CommissionAccruals",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<bool>(
                name: "IsTrialAtCompletion",
                schema: "subscription",
                table: "SUB_CommissionAccruals",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SubscriptionStatusAtCompletion",
                schema: "subscription",
                table: "SUB_CommissionAccruals",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            // CT-02 backfill (D-176): pre-CT statements have no
            // reconstructable trial split — NonTrial = Gross is the
            // honest label, applied BEFORE the TrialSplit check so
            // existing rows satisfy it.
            migrationBuilder.Sql(
                "UPDATE subscription.\"SUB_CommissionStatements\" SET \"NonTrialGrossCommission\" = \"GrossCommission\";");

            migrationBuilder.CreateTable(
                name: "SUB_CommissionDisclosures",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    SubscriptionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DisclosureVersion = table.Column<int>(type: "integer", nullable: false),
                    RatePercent = table.Column<decimal>(type: "numeric(9,4)", precision: 9, scale: 4, nullable: true),
                    RateSource = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    EnablementMode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    DisclosureText = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_CommissionDisclosures", x => x.Id);
                    table.CheckConstraint("CK_SUB_CommissionDisclosures_Kind", "\"Kind\" IN ('TrialStart', 'Enablement', 'MerchantAcknowledgement')");
                    table.CheckConstraint("CK_SUB_CommissionDisclosures_RatePercent", "\"RatePercent\" IS NULL OR (CAST(\"RatePercent\" AS numeric) >= 0 AND CAST(\"RatePercent\" AS numeric) <= 100)");
                    table.CheckConstraint("CK_SUB_CommissionDisclosures_Version", "\"DisclosureVersion\" >= 1");
                    table.ForeignKey(
                        name: "FK_SUB_CommissionDisclosures_SUB_Subscriptions_TenantId_Subscr~",
                        columns: x => new { x.TenantId, x.SubscriptionId },
                        principalSchema: "subscription",
                        principalTable: "SUB_Subscriptions",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionStatements_StatementNumber",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                columns: new[] { "TenantId", "StatementNumber" },
                unique: true,
                filter: "\"StatementNumber\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SUB_CommissionStatements_Kind",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                sql: "\"Kind\" IN ('Canonical', 'Final', 'SupplementalFinal', 'EpisodeFinal')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SUB_CommissionStatements_TrialSplit",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                sql: "CAST(\"TrialGrossCommission\" AS numeric) >= 0 AND CAST(\"NonTrialGrossCommission\" AS numeric) >= 0 AND CAST(\"TrialGrossCommission\" AS numeric) + CAST(\"NonTrialGrossCommission\" AS numeric) = CAST(\"GrossCommission\" AS numeric)");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionDisclosures_TenantId_CreatedAtUtc",
                schema: "subscription",
                table: "SUB_CommissionDisclosures",
                columns: new[] { "TenantId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionDisclosures_TenantId_SubscriptionId",
                schema: "subscription",
                table: "SUB_CommissionDisclosures",
                columns: new[] { "TenantId", "SubscriptionId" });

            // RLS (CT-03, D-176): split policies in the creating
            // migration. SELECT system OR platform OR own tenant;
            // INSERT system OR platform OR own tenant (the consent
            // endpoint runs in tenant scope and stamps its own
            // TenantId — WITH CHECK pins it); UPDATE/DELETE system
            // OR platform only (append-only consent proof; the EF
            // save guard refuses edits regardless).
            // Policied-table count 102 -> 103.
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionDisclosures\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionDisclosures\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY commission_disclosures_select ON subscription."SUB_CommissionDisclosures"
                  FOR SELECT
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
            migrationBuilder.Sql("""
                CREATE POLICY commission_disclosures_insert ON subscription."SUB_CommissionDisclosures"
                  FOR INSERT
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
            migrationBuilder.Sql("""
                CREATE POLICY commission_disclosures_update ON subscription."SUB_CommissionDisclosures"
                  FOR UPDATE
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true')
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true');
                """);
            migrationBuilder.Sql("""
                CREATE POLICY commission_disclosures_delete ON subscription."SUB_CommissionDisclosures"
                  FOR DELETE
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true');
                """);
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        GRANT SELECT, INSERT, UPDATE, DELETE ON subscription.""SUB_CommissionDisclosures"" TO dastarkhwan_app;
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Defensive down: consent records and trial snapshots
            // are financial history; refuse once any exists.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM subscription.""SUB_CommissionDisclosures"")
       OR EXISTS (SELECT 1 FROM subscription.""SUB_CommissionAccruals"" WHERE ""IsTrialAtCompletion"")
       OR EXISTS (SELECT 1 FROM subscription.""SUB_CommissionStatements"" WHERE ""StatementNumber"" IS NOT NULL) THEN
        RAISE EXCEPTION 'AddCommissionTrialBillingCt down refused: CT rows exist';
    END IF;
END
$$;");
            foreach (var cmd in new[] { "select", "insert", "update", "delete" })
                migrationBuilder.Sql(
                    $"DROP POLICY IF EXISTS commission_disclosures_{cmd} ON subscription.\"SUB_CommissionDisclosures\";");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionDisclosures\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionDisclosures\" DISABLE ROW LEVEL SECURITY;");
            migrationBuilder.DropTable(
                name: "SUB_CommissionDisclosures",
                schema: "subscription");

            migrationBuilder.DropIndex(
                name: "UX_SUB_CommissionStatements_StatementNumber",
                schema: "subscription",
                table: "SUB_CommissionStatements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SUB_CommissionStatements_Kind",
                schema: "subscription",
                table: "SUB_CommissionStatements");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SUB_CommissionStatements_TrialSplit",
                schema: "subscription",
                table: "SUB_CommissionStatements");

            migrationBuilder.DropColumn(
                name: "NonTrialGrossCommission",
                schema: "subscription",
                table: "SUB_CommissionStatements");

            migrationBuilder.DropColumn(
                name: "StatementNumber",
                schema: "subscription",
                table: "SUB_CommissionStatements");

            migrationBuilder.DropColumn(
                name: "TrialGrossCommission",
                schema: "subscription",
                table: "SUB_CommissionStatements");

            migrationBuilder.DropColumn(
                name: "IsTrialAtCompletion",
                schema: "subscription",
                table: "SUB_CommissionExceptions");

            migrationBuilder.DropColumn(
                name: "SubscriptionStatusAtCompletion",
                schema: "subscription",
                table: "SUB_CommissionExceptions");

            migrationBuilder.DropColumn(
                name: "CalcVersion",
                schema: "subscription",
                table: "SUB_CommissionAccruals");

            migrationBuilder.DropColumn(
                name: "IsTrialAtCompletion",
                schema: "subscription",
                table: "SUB_CommissionAccruals");

            migrationBuilder.DropColumn(
                name: "SubscriptionStatusAtCompletion",
                schema: "subscription",
                table: "SUB_CommissionAccruals");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SUB_CommissionStatements_Kind",
                schema: "subscription",
                table: "SUB_CommissionStatements",
                sql: "\"Kind\" IN ('Canonical', 'Final', 'SupplementalFinal')");
        }
    }
}
