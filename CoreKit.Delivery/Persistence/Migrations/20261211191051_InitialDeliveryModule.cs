using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Delivery.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialDeliveryModule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "delivery");

            migrationBuilder.CreateTable(
                name: "DEL_BranchDeliverySettings",
                schema: "delivery",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    FeeAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    RadiusKm = table.Column<decimal>(type: "numeric(8,2)", precision: 8, scale: 2, nullable: true),
                    AreaType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PolygonJson = table.Column<string>(type: "text", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DEL_BranchDeliverySettings", x => x.Id);
                    table.CheckConstraint("CK_DEL_BranchDeliverySettings_AreaType", "\"AreaType\" IN ('radius','polygon')");
                });

            migrationBuilder.CreateTable(
                name: "DEL_DeliveryAuditLogs",
                schema: "delivery",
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
                    table.PrimaryKey("PK_DEL_DeliveryAuditLogs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DEL_DeliveryJobs",
                schema: "delivery",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    AssignedRiderUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    AssignedRiderAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AssignedRiderByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    DispatchedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DeliveredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DEL_DeliveryJobs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DEL_DeliveryHistory",
                schema: "delivery",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    FromStatus = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    ToStatus = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DEL_DeliveryHistory", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DEL_DeliveryHistory_DEL_DeliveryJobs_JobId",
                        column: x => x.JobId,
                        principalSchema: "delivery",
                        principalTable: "DEL_DeliveryJobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DEL_BranchDeliverySettings_TenantId_BranchId",
                schema: "delivery",
                table: "DEL_BranchDeliverySettings",
                columns: new[] { "TenantId", "BranchId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DEL_DeliveryAuditLogs_TenantId_OccurredAtUtc",
                schema: "delivery",
                table: "DEL_DeliveryAuditLogs",
                columns: new[] { "TenantId", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_DEL_DeliveryHistory_JobId",
                schema: "delivery",
                table: "DEL_DeliveryHistory",
                column: "JobId");

            migrationBuilder.CreateIndex(
                name: "IX_DEL_DeliveryHistory_OrderId",
                schema: "delivery",
                table: "DEL_DeliveryHistory",
                column: "OrderId");

            migrationBuilder.CreateIndex(
                name: "IX_DEL_DeliveryJobs_OrderId",
                schema: "delivery",
                table: "DEL_DeliveryJobs",
                column: "OrderId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DEL_DeliveryJobs_TenantId_BranchId_Status",
                schema: "delivery",
                table: "DEL_DeliveryJobs",
                columns: new[] { "TenantId", "BranchId", "Status" });
            // ---- RLS (D-033 pattern): tenant_isolation on every delivery
            // table (all carry TenantId). Policies are not EF-modeled.
            foreach (var table in new[]
                     {
                         "DEL_BranchDeliverySettings", "DEL_DeliveryJobs",
                         "DEL_DeliveryHistory", "DEL_DeliveryAuditLogs"
                     })
            {
                migrationBuilder.Sql($"ALTER TABLE delivery.\"{table}\" ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"ALTER TABLE delivery.\"{table}\" FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"CREATE POLICY tenant_isolation ON delivery.\"{table}\"\n" +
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
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        EXECUTE 'GRANT USAGE ON SCHEMA delivery TO dastarkhwan_app';
        EXECUTE 'GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA delivery TO dastarkhwan_app';
        EXECUTE 'REVOKE UPDATE, DELETE ON delivery.""DEL_DeliveryAuditLogs"" FROM dastarkhwan_app';
        EXECUTE 'REVOKE UPDATE, DELETE ON delivery.""DEL_DeliveryHistory"" FROM dastarkhwan_app';
    END IF;
END
$$;");

            // H1: the tables above were just put under FORCE RLS and the
            // Store/Orders source tables already are; with no tenant GUC
            // the backfill INSERT...SELECTs would be refused / read zero
            // rows under the runtime role. Enter system scope for this
            // migration transaction before the backfill (the policies'
            // app.is_system leg admits it on both sides).
            migrationBuilder.Sql("SET LOCAL app.is_system = 'true';");

            // ---- Backfill from the pre-extraction Store/Orders columns.
            // Startup order runs Delivery BEFORE Store/Orders, so the old
            // columns still exist here; every block is guarded so a fresh
            // database (no store/orders tables yet) migrates cleanly.
            // Enums are string-stored in Orders ('Delivery',
            // 'AwaitingDispatch', Kind 'Fulfillment').
            migrationBuilder.Sql(@"
DO $$
BEGIN
    IF to_regclass('store.""STO_Branches""') IS NOT NULL
       AND EXISTS (SELECT 1 FROM information_schema.columns
                   WHERE table_schema = 'store' AND table_name = 'STO_Branches'
                     AND column_name = 'DeliveryEnabled') THEN
        EXECUTE $bf$
            INSERT INTO delivery.""DEL_BranchDeliverySettings""
                (""Id"", ""TenantId"", ""BranchId"", ""Enabled"", ""FeeAmount"", ""RadiusKm"",
                 ""AreaType"", ""PolygonJson"", ""CreatedAtUtc"", ""UpdatedAtUtc"", ""ConcurrencyStamp"")
            SELECT gen_random_uuid(), b.""TenantId"", b.""Id"", b.""DeliveryEnabled"",
                   b.""DeliveryFeeAmount"", b.""DeliveryRadiusKm"",
                   CASE WHEN lower(b.""DeliveryAreaType"") = 'polygon' THEN 'polygon' ELSE 'radius' END,
                   b.""DeliveryPolygonJson"", b.""CreatedAtUtc"", b.""UpdatedAtUtc"", gen_random_uuid()
            FROM store.""STO_Branches"" b
            ON CONFLICT (""TenantId"", ""BranchId"") DO NOTHING
        $bf$;
    END IF;

    IF to_regclass('orders.""ORD_Orders""') IS NOT NULL
       AND EXISTS (SELECT 1 FROM information_schema.columns
                   WHERE table_schema = 'orders' AND table_name = 'ORD_Orders'
                     AND column_name = 'AssignedRiderUserId') THEN
        EXECUTE $bf$
            INSERT INTO delivery.""DEL_DeliveryJobs""
                (""Id"", ""TenantId"", ""OrderId"", ""BranchId"", ""Status"",
                 ""AssignedRiderUserId"", ""AssignedRiderAtUtc"", ""AssignedRiderByUserId"",
                 ""DispatchedAtUtc"", ""DeliveredAtUtc"",
                 ""CreatedAtUtc"", ""UpdatedAtUtc"", ""ConcurrencyStamp"")
            SELECT gen_random_uuid(), o.""TenantId"", o.""Id"", o.""BranchId"",
                   CASE o.""FulfillmentStatus""
                       WHEN 'Dispatched' THEN 'Dispatched'
                       WHEN 'Delivered' THEN 'Delivered'
                       WHEN 'DeliveryFailed' THEN 'DeliveryFailed'
                       ELSE 'AwaitingDispatch' END,
                   o.""AssignedRiderUserId"", o.""AssignedRiderAtUtc"", o.""AssignedRiderByUserId"",
                   (SELECT max(h.""CreatedAtUtc"") FROM orders.""ORD_OrderStatusHistory"" h
                     WHERE h.""OrderId"" = o.""Id"" AND h.""Kind"" = 'Fulfillment'
                       AND h.""ToFulfillmentStatus"" = 'Dispatched'),
                   (SELECT max(h.""CreatedAtUtc"") FROM orders.""ORD_OrderStatusHistory"" h
                     WHERE h.""OrderId"" = o.""Id"" AND h.""Kind"" = 'Fulfillment'
                       AND h.""ToFulfillmentStatus"" = 'Delivered'),
                   o.""CreatedAtUtc"", o.""UpdatedAtUtc"", gen_random_uuid()
            FROM orders.""ORD_Orders"" o
            WHERE o.""OrderType"" = 'Delivery'
            ON CONFLICT (""OrderId"") DO NOTHING
        $bf$;
    END IF;

    IF to_regclass('orders.""ORD_OrderStatusHistory""') IS NOT NULL
       AND EXISTS (SELECT 1 FROM information_schema.columns
                   WHERE table_schema = 'orders' AND table_name = 'ORD_OrderStatusHistory'
                     AND column_name = 'ToFulfillmentStatus') THEN
        EXECUTE $bf$
            INSERT INTO delivery.""DEL_DeliveryHistory""
                (""Id"", ""TenantId"", ""JobId"", ""OrderId"", ""FromStatus"", ""ToStatus"",
                 ""Reason"", ""ActorUserId"", ""CreatedAtUtc"")
            SELECT h.""Id"", j.""TenantId"", j.""Id"", h.""OrderId"",
                   CASE WHEN h.""FromFulfillmentStatus"" IN
                        ('AwaitingDispatch','Dispatched','Delivered','DeliveryFailed')
                        THEN h.""FromFulfillmentStatus"" ELSE NULL END,
                   h.""ToFulfillmentStatus"", h.""Reason"", h.""ActorUserId"", h.""CreatedAtUtc""
            FROM orders.""ORD_OrderStatusHistory"" h
            JOIN delivery.""DEL_DeliveryJobs"" j ON j.""OrderId"" = h.""OrderId""
            WHERE h.""Kind"" = 'Fulfillment'
              AND h.""ToFulfillmentStatus"" IN
                  ('AwaitingDispatch','Dispatched','Delivered','DeliveryFailed')
            ON CONFLICT (""Id"") DO NOTHING
        $bf$;
    END IF;
END
$$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Destructive: delivery settings/jobs/history live only here
            // after the Store/Orders column-drop migrations; rolling back
            // past this migration loses them (restore from backup).
            migrationBuilder.DropTable(
                name: "DEL_BranchDeliverySettings",
                schema: "delivery");

            migrationBuilder.DropTable(
                name: "DEL_DeliveryAuditLogs",
                schema: "delivery");

            migrationBuilder.DropTable(
                name: "DEL_DeliveryHistory",
                schema: "delivery");

            migrationBuilder.DropTable(
                name: "DEL_DeliveryJobs",
                schema: "delivery");
        }
    }
}
