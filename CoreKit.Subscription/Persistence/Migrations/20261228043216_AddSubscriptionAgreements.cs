using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSubscriptionAgreements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SUB_Agreements",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    SubscriptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlanId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlanVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgreedPrice = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    BillingCycle = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Terms = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    ValidFromUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ValidUntilUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RenewalBehaviour = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EndReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_Agreements", x => x.Id);
                    table.CheckConstraint("CK_SUB_Agreements_Price", "\"AgreedPrice\" >= 0");
                    table.CheckConstraint("CK_SUB_Agreements_RenewalBehaviour", "\"RenewalBehaviour\" IN ('KeepAgreedPrice', 'FollowCatalogue')");
                    table.CheckConstraint("CK_SUB_Agreements_Status", "\"Status\" IN ('Active', 'Ended', 'Superseded')");
                    table.CheckConstraint("CK_SUB_Agreements_Validity", "\"ValidUntilUtc\" IS NULL OR \"ValidUntilUtc\" > \"ValidFromUtc\"");
                    table.ForeignKey(
                        name: "FK_SUB_Agreements_SUB_Subscriptions_TenantId_SubscriptionId",
                        columns: x => new { x.TenantId, x.SubscriptionId },
                        principalSchema: "subscription",
                        principalTable: "SUB_Subscriptions",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Agreements_TenantId_Status",
                schema: "subscription",
                table: "SUB_Agreements",
                columns: new[] { "TenantId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_Agreements_TenantId_SubscriptionId",
                schema: "subscription",
                table: "SUB_Agreements",
                columns: new[] { "TenantId", "SubscriptionId" });

            migrationBuilder.CreateIndex(
                name: "UX_SUB_Agreements_Subscription_Active",
                schema: "subscription",
                table: "SUB_Agreements",
                column: "SubscriptionId",
                unique: true,
                filter: "\"Status\" = 'Active'");
            // RLS (J-09, module-owns-its-policies): split policies in
            // the same migration that creates the table. SELECT system
            // OR platform OR own tenant (a tenant reads its own
            // agreement, never another's); INSERT/UPDATE/DELETE system
            // OR platform only — tenants have no agreement write path.
            // Service guards remain the primary control; RLS is the
            // database wall under both. Policied-table count 101 -> 102.
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_Agreements\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_Agreements\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY agreements_select ON subscription."SUB_Agreements"
                  FOR SELECT
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
            migrationBuilder.Sql("""
                CREATE POLICY agreements_insert ON subscription."SUB_Agreements"
                  FOR INSERT
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true');
                """);
            migrationBuilder.Sql("""
                CREATE POLICY agreements_update ON subscription."SUB_Agreements"
                  FOR UPDATE
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true')
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true');
                """);
            migrationBuilder.Sql("""
                CREATE POLICY agreements_delete ON subscription."SUB_Agreements"
                  FOR DELETE
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true');
                """);
            // Runtime-role grants (MoneyCorrections precedent).
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        GRANT SELECT, INSERT, UPDATE, DELETE ON subscription.""SUB_Agreements"" TO dastarkhwan_app;
    END IF;
END
$$;");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Defensive down: agreement rows are commercial history;
            // once any exists, dropping the table would destroy the
            // record of negotiated terms — refuse and forward-fix.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM subscription.""SUB_Agreements"") THEN
        RAISE EXCEPTION 'AddSubscriptionAgreements down refused: agreement rows exist';
    END IF;
END
$$;");
            foreach (var cmd in new[] { "select", "insert", "update", "delete" })
                migrationBuilder.Sql(
                    $"DROP POLICY IF EXISTS agreements_{cmd} ON subscription.\"SUB_Agreements\";");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_Agreements\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_Agreements\" DISABLE ROW LEVEL SECURITY;");
            migrationBuilder.DropTable(
                name: "SUB_Agreements",
                schema: "subscription");
        }
    }
}
