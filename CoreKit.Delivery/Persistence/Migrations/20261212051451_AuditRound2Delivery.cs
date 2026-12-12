using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Delivery.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AuditRound2Delivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsVoid",
                schema: "delivery",
                table: "DEL_DeliveryJobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "VoidedAtUtc",
                schema: "delivery",
                table: "DEL_DeliveryJobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DEL_DeliveryAssignmentHistory",
                schema: "delivery",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    RiderUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    PreviousRiderUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    AssignedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DEL_DeliveryAssignmentHistory", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DEL_DeliveryAssignmentHistory_DEL_DeliveryJobs_JobId",
                        column: x => x.JobId,
                        principalSchema: "delivery",
                        principalTable: "DEL_DeliveryJobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_DEL_DeliveryJobs_Status",
                schema: "delivery",
                table: "DEL_DeliveryJobs",
                sql: "\"Status\" IN ('AwaitingDispatch','Dispatched','Delivered','DeliveryFailed')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DEL_BranchDeliverySettings_Money",
                schema: "delivery",
                table: "DEL_BranchDeliverySettings",
                sql: "\"FeeAmount\" >= 0 AND (\"RadiusKm\" IS NULL OR \"RadiusKm\" > 0)");

            migrationBuilder.CreateIndex(
                name: "IX_DEL_DeliveryAssignmentHistory_JobId",
                schema: "delivery",
                table: "DEL_DeliveryAssignmentHistory",
                column: "JobId");

            migrationBuilder.CreateIndex(
                name: "IX_DEL_DeliveryAssignmentHistory_OrderId",
                schema: "delivery",
                table: "DEL_DeliveryAssignmentHistory",
                column: "OrderId");

            // ---- RLS tenant_isolation (D-033 pattern; policies are not
            // EF-modeled). F-08: system/platform legs sit OUTSIDE any parent
            // EXISTS so orphan cleanup/repair works under system scope while
            // tenant/no-context remains hidden.
            migrationBuilder.Sql("ALTER TABLE delivery.\"DEL_DeliveryAssignmentHistory\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE delivery.\"DEL_DeliveryAssignmentHistory\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql(
                "CREATE POLICY tenant_isolation ON delivery.\"DEL_DeliveryAssignmentHistory\"\n" +
                "  FOR ALL\n" +
                "  USING (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)\n" +
                "  WITH CHECK (current_setting('app.is_system', true) = 'true'\n" +
                "    OR current_setting('app.is_platform_admin', true) = 'true'\n" +
                "    OR \"TenantId\" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);");
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT USAGE ON SCHEMA delivery TO dastarkhwan_app';
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA delivery TO dastarkhwan_app';
        EXECUTE 'REVOKE UPDATE, DELETE ON delivery.""DEL_DeliveryAssignmentHistory"" FROM dastarkhwan_app';
    END IF;
END
$$;");

            // D-08/F-13 backfill: jobs of already-cancelled/rejected orders
            // become void (rider cleared). Guarded: on a fresh database the
            // orders schema does not exist yet (Delivery migrates before
            // Orders). SET LOCAL enters system scope for FORCE RLS.
            migrationBuilder.Sql("SET LOCAL app.is_system = 'true';");
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF to_regclass('orders.""ORD_Orders""') IS NOT NULL THEN
        UPDATE delivery.""DEL_DeliveryJobs"" j
        SET ""IsVoid"" = true, ""VoidedAtUtc"" = now(),
            ""AssignedRiderUserId"" = NULL, ""AssignedRiderAtUtc"" = NULL,
            ""AssignedRiderByUserId"" = NULL
        FROM orders.""ORD_Orders"" o
        WHERE o.""Id"" = j.""OrderId"" AND o.""TenantId"" = j.""TenantId""
          AND o.""OrderStatus"" IN ('Cancelled', 'Rejected')
          AND j.""Status"" <> 'Delivered' AND NOT j.""IsVoid"";
    END IF;
END
$$;");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DEL_DeliveryAssignmentHistory",
                schema: "delivery");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DEL_DeliveryJobs_Status",
                schema: "delivery",
                table: "DEL_DeliveryJobs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DEL_BranchDeliverySettings_Money",
                schema: "delivery",
                table: "DEL_BranchDeliverySettings");

            migrationBuilder.DropColumn(
                name: "IsVoid",
                schema: "delivery",
                table: "DEL_DeliveryJobs");

            migrationBuilder.DropColumn(
                name: "VoidedAtUtc",
                schema: "delivery",
                table: "DEL_DeliveryJobs");
        }
    }
}
