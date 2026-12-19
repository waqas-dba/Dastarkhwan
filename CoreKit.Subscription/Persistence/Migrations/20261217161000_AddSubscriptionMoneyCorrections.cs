using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSubscriptionMoneyCorrections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SUB_MoneyCorrections",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    SubscriptionId = table.Column<Guid>(type: "uuid", nullable: true),
                    InvoiceId = table.Column<Guid>(type: "uuid", nullable: true),
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    Days = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Before = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    After = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_MoneyCorrections", x => x.Id);
                    table.CheckConstraint("CK_SUB_MoneyCorrections_Amounts", "\"Amount\" >= 0 AND \"Days\" >= 0");
                });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_MoneyCorrections_InvoiceId",
                schema: "subscription",
                table: "SUB_MoneyCorrections",
                column: "InvoiceId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_MoneyCorrections_PaymentId",
                schema: "subscription",
                table: "SUB_MoneyCorrections",
                column: "PaymentId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_MoneyCorrections_TenantId_CreatedAtUtc",
                schema: "subscription",
                table: "SUB_MoneyCorrections",
                columns: new[] { "TenantId", "CreatedAtUtc" });
            // RLS (module-owns-its-policies): SUB_MoneyCorrections is tenant-direct,
            // so it ships ENABLE + FORCE + tenant_isolation in the same
            // migration that creates it, predicate verbatim from the
            // module's existing tenant-direct tables.
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_MoneyCorrections\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_MoneyCorrections\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON subscription."SUB_MoneyCorrections"
                  FOR ALL
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
            // Runtime-role grant (zones/boundary precedent): default
            // privileges cover it when the role script ran first; this
            // guarded grant covers the opposite order.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON subscription.""SUB_MoneyCorrections"" TO dastarkhwan_app';
    END IF;
END
$$;");
            // MVP-05: a Voided payment releases its (method, reference)
            // like Rejected/Expired/Withdrawn, so a corrected resubmission
            // is not blocked by the cancelled record. Expression index is
            // not EF-modeled (D-031 precedent); restate by hand.
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS subscription.\"UX_SUB_ManualPayments_Method_Reference\";");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_SUB_ManualPayments_Method_Reference\" " +
                "ON subscription.\"SUB_ManualPayments\" (upper(\"Method\"), upper(\"Reference\")) " +
                "WHERE \"Status\" NOT IN ('Rejected', 'Expired', 'Withdrawn', 'Voided');");
            // MVP-05 partial payments make Paid < Total a normal state.
            // CAST keeps the balance check numeric on every provider
            // (SQLite test stores decimals as text, where '400' <= '1000'
            // is false lexicographically).
            // IF EXISTS (owner console 2026-12-19): a database whose
            // constraint was already dropped/renamed by hand must not
            // fail startup migration — the ADD below restates it.
            // Same idempotency precedent as the DROP INDEX IF EXISTS
            // above and AddBranchPause's ADD COLUMN IF NOT EXISTS.
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_Invoices\" DROP CONSTRAINT IF EXISTS \"CK_SUB_Invoices_Balance\";");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_Invoices\" ADD CONSTRAINT \"CK_SUB_Invoices_Balance\" " +
                "CHECK (CAST(\"Total\" AS numeric) >= 0 AND CAST(\"Paid\" AS numeric) >= 0 " +
                "AND CAST(\"Paid\" AS numeric) <= CAST(\"Total\" AS numeric));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS subscription.\"UX_SUB_ManualPayments_Method_Reference\";");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX \"UX_SUB_ManualPayments_Method_Reference\" " +
                "ON subscription.\"SUB_ManualPayments\" (upper(\"Method\"), upper(\"Reference\")) " +
                "WHERE \"Status\" NOT IN ('Rejected', 'Expired', 'Withdrawn');");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON subscription.\"SUB_MoneyCorrections\";");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_MoneyCorrections\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscription.\"SUB_MoneyCorrections\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.DropTable(
                name: "SUB_MoneyCorrections",
                schema: "subscription");
        }
    }
}
