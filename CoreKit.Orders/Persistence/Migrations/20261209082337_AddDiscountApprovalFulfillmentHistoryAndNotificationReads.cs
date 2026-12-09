using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDiscountApprovalFulfillmentHistoryAndNotificationReads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FromFulfillmentStatus",
                schema: "orders",
                table: "ORD_OrderStatusHistory",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            // The scaffolded default is corrected by hand to "Status":
            // every pre-B-05 history row IS a status entry (D-124, B-05),
            // so the backfill must name them that, never an empty string.
            migrationBuilder.AddColumn<string>(
                name: "Kind",
                schema: "orders",
                table: "ORD_OrderStatusHistory",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Status");

            migrationBuilder.AddColumn<string>(
                name: "ToFulfillmentStatus",
                schema: "orders",
                table: "ORD_OrderStatusHistory",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DiscountApprovalExercised",
                schema: "orders",
                table: "ORD_Orders",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "DiscountApprovalThresholdPercent",
                schema: "orders",
                table: "ORD_Orders",
                type: "numeric(5,2)",
                precision: 5,
                scale: 2,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ORD_OrderNotificationReads",
                schema: "orders",
                columns: table => new
                {
                    NotificationId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReadAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ORD_OrderNotificationReads", x => new { x.NotificationId, x.UserId });
                    table.ForeignKey(
                        name: "FK_ORD_OrderNotificationReads_ORD_OrderNotifications_Notificat~",
                        column: x => x.NotificationId,
                        principalSchema: "orders",
                        principalTable: "ORD_OrderNotifications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_OrderNotificationReads_UserId",
                schema: "orders",
                table: "ORD_OrderNotificationReads",
                column: "UserId");

            // RLS go-live gate (D-033/D-124): the module ships its RLS policy
            // in the same migration that creates its table (the module-owns-
            // its-policies rule). ORD_OrderNotificationReads is classification
            // (c) child-via-parent — it carries no TenantId of its own — so
            // its policy is the EXISTS-over-parent predicate shape of
            // ORD_OrderPayments, with ORD_OrderNotifications as the parent.
            // This takes the forced-RLS total 47 → 48. Runtime stays gated
            // by Access:Rls:Enabled (default false), exactly as the other
            // policy migrations. Policies are not EF-modeled, so the model
            // snapshot does not change for this part. Down drops the policy
            // first.
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderNotificationReads\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderNotificationReads\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_OrderNotificationReads"
                  FOR ALL
                  USING (EXISTS (
                SELECT 1 FROM orders."ORD_OrderNotifications" p
                WHERE p."Id" = "NotificationId"
                AND (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                ))
                  WITH CHECK (EXISTS (
                SELECT 1 FROM orders."ORD_OrderNotifications" p
                WHERE p."Id" = "NotificationId"
                AND (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                ));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_OrderNotificationReads\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderNotificationReads\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_OrderNotificationReads\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.DropTable(
                name: "ORD_OrderNotificationReads",
                schema: "orders");

            migrationBuilder.DropColumn(
                name: "FromFulfillmentStatus",
                schema: "orders",
                table: "ORD_OrderStatusHistory");

            migrationBuilder.DropColumn(
                name: "Kind",
                schema: "orders",
                table: "ORD_OrderStatusHistory");

            migrationBuilder.DropColumn(
                name: "ToFulfillmentStatus",
                schema: "orders",
                table: "ORD_OrderStatusHistory");

            migrationBuilder.DropColumn(
                name: "DiscountApprovalExercised",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "DiscountApprovalThresholdPercent",
                schema: "orders",
                table: "ORD_Orders");
        }
    }
}
