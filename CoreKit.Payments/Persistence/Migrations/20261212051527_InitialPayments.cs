using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Payments.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "payments");

            migrationBuilder.CreateTable(
                name: "PAY_CodPayments",
                schema: "payments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ExpectedAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    CollectedAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    CollectIdempotencyKey = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    CollectReference = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    CollectedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CollectedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FailureReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PAY_CodPayments", x => x.Id);
                    table.CheckConstraint("CK_PAY_CodPayments_Amounts", "\"ExpectedAmount\" >= 0 AND (\"CollectedAmount\" IS NULL OR \"CollectedAmount\" >= 0)");
                    table.CheckConstraint("CK_PAY_CodPayments_Status", "\"Status\" IN ('Pending','Collected','Failed','Cancelled')");
                });

            migrationBuilder.CreateTable(
                name: "PAY_PaymentsAuditLogs",
                schema: "payments",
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
                    table.PrimaryKey("PK_PAY_PaymentsAuditLogs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PAY_CodPaymentHistory",
                schema: "payments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CodPaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    FromStatus = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    ToStatus = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PAY_CodPaymentHistory", x => x.Id);
                    table.CheckConstraint("CK_PAY_CodPaymentHistory_ToStatus", "\"ToStatus\" IN ('Pending','Collected','Failed','Cancelled')");
                    table.ForeignKey(
                        name: "FK_PAY_CodPaymentHistory_PAY_CodPayments_CodPaymentId",
                        column: x => x.CodPaymentId,
                        principalSchema: "payments",
                        principalTable: "PAY_CodPayments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PAY_CodPaymentHistory_CodPaymentId",
                schema: "payments",
                table: "PAY_CodPaymentHistory",
                column: "CodPaymentId");

            migrationBuilder.CreateIndex(
                name: "IX_PAY_CodPaymentHistory_OrderId",
                schema: "payments",
                table: "PAY_CodPaymentHistory",
                column: "OrderId");

            migrationBuilder.CreateIndex(
                name: "IX_PAY_CodPayments_OrderId",
                schema: "payments",
                table: "PAY_CodPayments",
                column: "OrderId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PAY_CodPayments_TenantId_BranchId_Status_CreatedAtUtc",
                schema: "payments",
                table: "PAY_CodPayments",
                columns: new[] { "TenantId", "BranchId", "Status", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PAY_CodPayments_TenantId_CollectIdempotencyKey",
                schema: "payments",
                table: "PAY_CodPayments",
                columns: new[] { "TenantId", "CollectIdempotencyKey" },
                unique: true,
                filter: "\"CollectIdempotencyKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PAY_PaymentsAuditLogs_TenantId_OccurredAtUtc",
                schema: "payments",
                table: "PAY_PaymentsAuditLogs",
                columns: new[] { "TenantId", "OccurredAtUtc" });

            // ---- RLS tenant_isolation (D-033 pattern; policies are not
            // EF-modeled). F-08: system/platform legs sit OUTSIDE any parent
            // EXISTS so orphan cleanup/repair works under system scope while
            // tenant/no-context remains hidden.
            migrationBuilder.Sql("ALTER TABLE payments.\"PAY_CodPayments\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE payments.\"PAY_CodPayments\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON payments.\"PAY_CodPayments\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            // Review R3 (M-5): history is append-only for tenant/platform
            // contexts; DELETE is system-scope only so tenant purge works
            // post-RLS without making history tenant-deletable. UPDATE is
            // system-only (repair), never an application path.
            migrationBuilder.Sql("ALTER TABLE payments.\"PAY_CodPaymentHistory\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE payments.\"PAY_CodPaymentHistory\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON payments.\"PAY_CodPaymentHistory\"\n" +
                "  FOR SELECT\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_insert ON payments.\"PAY_CodPaymentHistory\"\n" +
                "  FOR INSERT\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql(
                "CREATE POLICY system_update ON payments.\"PAY_CodPaymentHistory\"\n" +
                "  FOR UPDATE\n" +
                "  USING (current_setting('app.is_system', true) = 'true')\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true');");
            migrationBuilder.Sql(
                "CREATE POLICY system_delete ON payments.\"PAY_CodPaymentHistory\"\n" +
                "  FOR DELETE\n" +
                "  USING (current_setting('app.is_system', true) = 'true');");
            // Audit logs are retained through tenant purge: no DELETE
            // policy at all (fail closed), UPDATE system-only.
            migrationBuilder.Sql("ALTER TABLE payments.\"PAY_PaymentsAuditLogs\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE payments.\"PAY_PaymentsAuditLogs\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON payments.\"PAY_PaymentsAuditLogs\"\n" +
                "  FOR SELECT\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_insert ON payments.\"PAY_PaymentsAuditLogs\"\n" +
                "  FOR INSERT\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql(
                "CREATE POLICY system_update ON payments.\"PAY_PaymentsAuditLogs\"\n" +
                "  FOR UPDATE\n" +
                "  USING (current_setting('app.is_system', true) = 'true')\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true');");
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT USAGE ON SCHEMA payments TO dastarkhwan_app';
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA payments TO dastarkhwan_app';
        EXECUTE 'REVOKE UPDATE, DELETE ON payments.""PAY_PaymentsAuditLogs"" FROM dastarkhwan_app';
        -- M-5: history DELETE stays granted; the system_delete RLS policy
        -- is the gate, so purge (system scope) works and tenant contexts
        -- cannot delete history. UPDATE is revoked (append-only).
        EXECUTE 'REVOKE UPDATE ON payments.""PAY_CodPaymentHistory"" FROM dastarkhwan_app';
    END IF;
END
$$;");

            // D-149 backfill COD rows from existing delivery orders
            // (Payments migrates last, after Orders). Net-paid -> Collected,
            // cancelled/rejected unpaid -> Cancelled, otherwise Pending.
            // Guarded for a fresh database where orders do not exist yet.
            // SET LOCAL enters system scope for FORCE RLS on both sides.
            migrationBuilder.Sql("SET LOCAL app.is_system = 'true';");
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF to_regclass('orders.""ORD_Orders""') IS NOT NULL THEN
        INSERT INTO payments.""PAY_CodPayments""
            (""Id"", ""TenantId"", ""OrderId"", ""BranchId"", ""Status"",
             ""ExpectedAmount"", ""CollectedAmount"", ""Currency"",
             ""CollectIdempotencyKey"", ""CollectReference"",
             ""CollectedByUserId"", ""CollectedAtUtc"", ""FailureReason"",
             ""CreatedAtUtc"", ""UpdatedAtUtc"", ""ConcurrencyStamp"")
        -- Review R3 (H-3/M-2): zero-total orders are Collected (nothing
        -- to collect; a cancelled zero-total order stays Cancelled);
        -- CollectedAmount is the ACTUAL net paid (overpay is recorded
        -- truthfully, never falsified to Total); ExpectedAmount is the
        -- amount the COD collection had to collect — net paid when
        -- collected, the outstanding (Total - net) when pending/cancelled
        -- after a partial payment.
        SELECT gen_random_uuid(), o.""TenantId"", o.""Id"", o.""BranchId"",
            CASE
                WHEN o.""OrderStatus"" IN ('Cancelled', 'Rejected')
                     AND ((o.""AmountPaid"" - o.""AmountRefunded"") < o.""Total"" OR o.""Total"" = 0)
                    THEN 'Cancelled'
                WHEN (o.""AmountPaid"" - o.""AmountRefunded"") >= o.""Total"" THEN 'Collected'
                ELSE 'Pending'
            END,
            CASE WHEN (o.""AmountPaid"" - o.""AmountRefunded"") >= o.""Total""
                      AND NOT (o.""OrderStatus"" IN ('Cancelled', 'Rejected') AND o.""Total"" = 0)
                 THEN GREATEST(o.""AmountPaid"" - o.""AmountRefunded"", 0)
                 ELSE GREATEST(o.""Total"" - (o.""AmountPaid"" - o.""AmountRefunded""), 0) END,
            CASE WHEN (o.""AmountPaid"" - o.""AmountRefunded"") >= o.""Total""
                      AND NOT (o.""OrderStatus"" IN ('Cancelled', 'Rejected') AND o.""Total"" = 0)
                 THEN GREATEST(o.""AmountPaid"" - o.""AmountRefunded"", 0) ELSE NULL END,
            o.""Currency"", NULL, NULL, NULL,
            CASE WHEN (o.""AmountPaid"" - o.""AmountRefunded"") >= o.""Total""
                      AND NOT (o.""OrderStatus"" IN ('Cancelled', 'Rejected') AND o.""Total"" = 0)
                 THEN now() ELSE NULL END,
            NULL, now(), NULL, gen_random_uuid()
        FROM orders.""ORD_Orders"" o
        WHERE o.""OrderType"" = 'Delivery'
        ON CONFLICT (""OrderId"") DO NOTHING;
        INSERT INTO payments.""PAY_CodPaymentHistory""
            (""Id"", ""TenantId"", ""CodPaymentId"", ""OrderId"",
             ""FromStatus"", ""ToStatus"", ""Amount"", ""Reason"",
             ""ActorUserId"", ""CreatedAtUtc"")
        SELECT gen_random_uuid(), p.""TenantId"", p.""Id"", p.""OrderId"",
            NULL, p.""Status"", p.""CollectedAmount"",
            'Backfilled from existing delivery order (D-149).', NULL, now()
        FROM payments.""PAY_CodPayments"" p;
    END IF;
END
$$;");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PAY_CodPaymentHistory",
                schema: "payments");

            migrationBuilder.DropTable(
                name: "PAY_PaymentsAuditLogs",
                schema: "payments");

            migrationBuilder.DropTable(
                name: "PAY_CodPayments",
                schema: "payments");
        }
    }
}
