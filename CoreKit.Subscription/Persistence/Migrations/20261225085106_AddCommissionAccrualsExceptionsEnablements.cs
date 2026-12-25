using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Subscription.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCommissionAccrualsExceptionsEnablements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SUB_CommissionAccruals",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: true),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderNumber = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    Channel = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    OrderType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SubscriptionId = table.Column<Guid>(type: "uuid", nullable: true),
                    PlanVersionId = table.Column<Guid>(type: "uuid", nullable: true),
                    OrderTotal = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    RatePercent = table.Column<decimal>(type: "numeric(9,4)", precision: 9, scale: 4, nullable: false),
                    RateSource = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    RateId = table.Column<Guid>(type: "uuid", nullable: true),
                    CommissionAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AccruedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    IsShadow = table.Column<bool>(type: "boolean", nullable: false),
                    StatementId = table.Column<Guid>(type: "uuid", nullable: true),
                    StatementedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_CommissionAccruals", x => x.Id);
                    table.UniqueConstraint("AK_SUB_CommissionAccruals_Tenant_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_SUB_CommissionAccruals_CommissionAmount", "CAST(\"CommissionAmount\" AS numeric) >= 0");
                    table.CheckConstraint("CK_SUB_CommissionAccruals_OrderTotal", "CAST(\"OrderTotal\" AS numeric) >= 0");
                    table.CheckConstraint("CK_SUB_CommissionAccruals_RateIdShape", "(\"RateSource\" IN ('RecoveryOverride', 'PlanVersion')) = (\"RateId\" IS NULL)");
                    table.CheckConstraint("CK_SUB_CommissionAccruals_RatePercent", "CAST(\"RatePercent\" AS numeric) >= 0 AND CAST(\"RatePercent\" AS numeric) <= 100");
                    table.CheckConstraint("CK_SUB_CommissionAccruals_RateSource", "\"RateSource\" IN ('Branch', 'Tenant', 'PlanVersion', 'Platform', 'RecoveryOverride')");
                    table.ForeignKey(
                        name: "FK_SUB_CommissionAccruals_SUB_CommissionRates_RateId",
                        column: x => x.RateId,
                        principalSchema: "subscription",
                        principalTable: "SUB_CommissionRates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SUB_CommissionAccruals_SUB_Subscriptions_TenantId_Subscript~",
                        columns: x => new { x.TenantId, x.SubscriptionId },
                        principalSchema: "subscription",
                        principalTable: "SUB_Subscriptions",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SUB_CommissionEnablements",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    FromUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ToUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClosedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ClosedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FinalStatementState = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                    FinalForceRequested = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_CommissionEnablements", x => x.Id);
                    table.UniqueConstraint("AK_SUB_CommissionEnablements_Tenant_Id", x => new { x.TenantId, x.Id });
                    table.CheckConstraint("CK_SUB_CommissionEnablements_FinalState", "\"FinalStatementState\" IS NULL OR \"FinalStatementState\" IN ('Pending', 'PendingFlag', 'PendingExceptions')");
                    table.CheckConstraint("CK_SUB_CommissionEnablements_Interval", "\"ToUtc\" IS NULL OR \"ToUtc\" > \"FromUtc\"");
                    table.CheckConstraint("CK_SUB_CommissionEnablements_Mode", "\"Mode\" IN ('Shadow', 'Live')");
                });

            migrationBuilder.CreateTable(
                name: "SUB_CommissionSyncStates",
                schema: "subscription",
                columns: table => new
                {
                    Stream = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    LastTimestampUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastId = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastBatchCount = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_CommissionSyncStates", x => x.Stream);
                });

            migrationBuilder.CreateTable(
                name: "SUB_CommissionExceptions",
                schema: "subscription",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: true),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: true),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderNumber = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                    Channel = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    OrderType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    OrderTotal = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    IsShadow = table.Column<bool>(type: "boolean", nullable: false),
                    SubscriptionId = table.Column<Guid>(type: "uuid", nullable: true),
                    PlanVersionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ResolutionKind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: true),
                    FirstSeenAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastSeenAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    ResolvedAccrualId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResolvedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ResolvedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResolutionNote = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ResolutionIdempotencyKey = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    ResolutionFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SUB_CommissionExceptions", x => x.Id);
                    table.CheckConstraint("CK_SUB_CommissionExceptions_AttemptCount", "\"AttemptCount\" >= 0");
                    table.CheckConstraint("CK_SUB_CommissionExceptions_Reason", "\"Reason\" IN ('NoRateConfigured', 'CurrencyMismatch', 'OrderFactsMissing')");
                    table.CheckConstraint("CK_SUB_CommissionExceptions_ResolutionKind", "\"ResolutionKind\" IS NULL OR \"ResolutionKind\" IN ('EffectiveRate', 'RecoveryOverride', 'Waived', 'ResolvedByAccrual')");
                    table.CheckConstraint("CK_SUB_CommissionExceptions_Status", "\"Status\" IN ('Open', 'Resolved', 'Waived')");
                    table.ForeignKey(
                        name: "FK_SUB_CommissionExceptions_SUB_CommissionAccruals_TenantId_Re~",
                        columns: x => new { x.TenantId, x.ResolvedAccrualId },
                        principalSchema: "subscription",
                        principalTable: "SUB_CommissionAccruals",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionAccruals_RateId",
                schema: "subscription",
                table: "SUB_CommissionAccruals",
                column: "RateId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionAccruals_StatementId",
                schema: "subscription",
                table: "SUB_CommissionAccruals",
                column: "StatementId");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionAccruals_TenantId_BranchId_CompletedAtUtc",
                schema: "subscription",
                table: "SUB_CommissionAccruals",
                columns: new[] { "TenantId", "BranchId", "CompletedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionAccruals_TenantId_SubscriptionId",
                schema: "subscription",
                table: "SUB_CommissionAccruals",
                columns: new[] { "TenantId", "SubscriptionId" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionAccruals_UnstatementedLive",
                schema: "subscription",
                table: "SUB_CommissionAccruals",
                columns: new[] { "TenantId", "CompletedAtUtc" },
                filter: "\"StatementId\" IS NULL AND \"IsShadow\" = false");

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionAccruals_OrderId",
                schema: "subscription",
                table: "SUB_CommissionAccruals",
                column: "OrderId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionEnablements_TenantId_FromUtc",
                schema: "subscription",
                table: "SUB_CommissionEnablements",
                columns: new[] { "TenantId", "FromUtc" });

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionEnablements_Tenant_Open",
                schema: "subscription",
                table: "SUB_CommissionEnablements",
                column: "TenantId",
                unique: true,
                filter: "\"ToUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionExceptions_OpenQueue",
                schema: "subscription",
                table: "SUB_CommissionExceptions",
                columns: new[] { "Status", "FirstSeenAtUtc" },
                filter: "\"Status\" = 'Open'");

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionExceptions_TenantId_ResolvedAccrualId",
                schema: "subscription",
                table: "SUB_CommissionExceptions",
                columns: new[] { "TenantId", "ResolvedAccrualId" });

            migrationBuilder.CreateIndex(
                name: "IX_SUB_CommissionExceptions_TenantId_Status",
                schema: "subscription",
                table: "SUB_CommissionExceptions",
                columns: new[] { "TenantId", "Status" });

            migrationBuilder.CreateIndex(
                name: "UX_SUB_CommissionExceptions_OrderId",
                schema: "subscription",
                table: "SUB_CommissionExceptions",
                column: "OrderId",
                unique: true);

            // RLS (BILL-04, BILL-02 §2.2/§4.2/§5.1, module-owns-its-
            // policies): split policies in the same migration that
            // creates the tables. Enablements/accruals/exceptions:
            // SELECT system OR platform OR own tenant; INSERT/
            // UPDATE/DELETE system OR platform only — tenants have
            // no commission write path at any layer (accrual writes
            // run in system scope via hook adapter/sweep, operator
            // acts in platform scope). Sync states: system only, no
            // tenant/platform read path. Service guards remain the
            // primary control; RLS is the database wall under both.
            foreach (var table in new[]
                     {
                         "SUB_CommissionEnablements",
                         "SUB_CommissionAccruals",
                         "SUB_CommissionExceptions",
                     })
            {
                var prefix = table switch
                {
                    "SUB_CommissionEnablements" => "commission_enablements",
                    "SUB_CommissionAccruals" => "commission_accruals",
                    _ => "commission_exceptions",
                };
                migrationBuilder.Sql(
                    $"ALTER TABLE subscription.\"{table}\" ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"ALTER TABLE subscription.\"{table}\" FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"""
                    CREATE POLICY {prefix}_select ON subscription."{table}"
                      FOR SELECT
                      USING (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true'
                    OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                    """);
                migrationBuilder.Sql($"""
                    CREATE POLICY {prefix}_insert ON subscription."{table}"
                      FOR INSERT
                      WITH CHECK (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true');
                    """);
                migrationBuilder.Sql($"""
                    CREATE POLICY {prefix}_update ON subscription."{table}"
                      FOR UPDATE
                      USING (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true')
                      WITH CHECK (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true');
                    """);
                migrationBuilder.Sql($"""
                    CREATE POLICY {prefix}_delete ON subscription."{table}"
                      FOR DELETE
                      USING (current_setting('app.is_system', true) = 'true'
                    OR current_setting('app.is_platform_admin', true) = 'true');
                    """);
            }
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionSyncStates\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionSyncStates\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY commission_sync_states_system ON subscription."SUB_CommissionSyncStates"
                  FOR ALL
                  USING (current_setting('app.is_system', true) = 'true')
                  WITH CHECK (current_setting('app.is_system', true) = 'true');
                """);
            // Runtime-role grants (MoneyCorrections precedent):
            // default privileges cover it when the role script ran
            // first; this guarded grant covers the opposite order.
            migrationBuilder.Sql(@"
DO $$
DECLARE
    t text;
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        FOREACH t IN ARRAY ARRAY['SUB_CommissionEnablements', 'SUB_CommissionAccruals',
                                 'SUB_CommissionExceptions', 'SUB_CommissionSyncStates']
        LOOP
            EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON subscription.%I TO dastarkhwan_app', t);
        END LOOP;
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Defensive down (BILL-02 §12.2): pre-live only. Once any
            // enablement, accrual or exception exists, dropping
            // these tables would destroy financial history — refuse
            // and disable/forward-fix instead. Sync cursors alone
            // are operational state and do not block the down.
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM subscription.""SUB_CommissionAccruals"")
       OR EXISTS (SELECT 1 FROM subscription.""SUB_CommissionExceptions"")
       OR EXISTS (SELECT 1 FROM subscription.""SUB_CommissionEnablements"") THEN
        RAISE EXCEPTION 'AddCommissionAccrualsExceptionsEnablements down refused: commission financial rows exist (pre-live rollback only)';
    END IF;
END
$$;");
            foreach (var (table, prefix) in new[]
                     {
                         ("SUB_CommissionEnablements", "commission_enablements"),
                         ("SUB_CommissionAccruals", "commission_accruals"),
                         ("SUB_CommissionExceptions", "commission_exceptions"),
                     })
            {
                foreach (var cmd in new[] { "select", "insert", "update", "delete" })
                    migrationBuilder.Sql(
                        $"DROP POLICY IF EXISTS {prefix}_{cmd} ON subscription.\"{table}\";");
                migrationBuilder.Sql(
                    $"ALTER TABLE subscription.\"{table}\" NO FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"ALTER TABLE subscription.\"{table}\" DISABLE ROW LEVEL SECURITY;");
            }
            migrationBuilder.Sql(
                "DROP POLICY IF EXISTS commission_sync_states_system ON subscription.\"SUB_CommissionSyncStates\";");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionSyncStates\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "ALTER TABLE subscription.\"SUB_CommissionSyncStates\" DISABLE ROW LEVEL SECURITY;");
            migrationBuilder.DropTable(
                name: "SUB_CommissionEnablements",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_CommissionExceptions",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_CommissionSyncStates",
                schema: "subscription");

            migrationBuilder.DropTable(
                name: "SUB_CommissionAccruals",
                schema: "subscription");
        }
    }
}
