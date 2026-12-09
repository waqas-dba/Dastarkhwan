using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTableSessionsAndDineInOrderLink : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "TableId",
                schema: "orders",
                table: "ORD_Orders",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TableSessionId",
                schema: "orders",
                table: "ORD_Orders",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ORD_TableSessions",
                schema: "orders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    StoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    BranchId = table.Column<Guid>(type: "uuid", nullable: false),
                    TableId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    WaiterUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    OpenedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CustomerName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    CustomerPhone = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    OpenedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    BillRequestedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ClosedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ClosedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CancelReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ORD_TableSessions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_Orders_TenantId_TableSessionId",
                schema: "orders",
                table: "ORD_Orders",
                columns: new[] { "TenantId", "TableSessionId" });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_TableSessions_TenantId_BranchId_Status",
                schema: "orders",
                table: "ORD_TableSessions",
                columns: new[] { "TenantId", "BranchId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_TableSessions_TenantId_TableId",
                schema: "orders",
                table: "ORD_TableSessions",
                columns: new[] { "TenantId", "TableId" },
                unique: true,
                filter: "\"Status\" IN ('Open', 'BillRequested')");

            migrationBuilder.CreateIndex(
                name: "IX_ORD_TableSessions_TenantId_TableId_Status",
                schema: "orders",
                table: "ORD_TableSessions",
                columns: new[] { "TenantId", "TableId", "Status" });

            // RLS go-live gate (D-033/D-121): the module ships its RLS policy
            // in the same migration that creates its table (the module-owns-
            // its-policies rule). ORD_TableSessions is classification
            // (a) tenant-direct (TenantId on the row), so its policy is the
            // ORD_Orders predicate shape verbatim. This takes the forced-RLS
            // total 46 → 47. Runtime stays gated by Access:Rls:Enabled
            // (default false), exactly as the other policy migrations.
            // Policies are not EF-modeled, so the model snapshot does not
            // change for this part. Down drops the policy first.
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_TableSessions\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_TableSessions\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_TableSessions"
                  FOR ALL
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_TableSessions\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_TableSessions\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_TableSessions\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.DropTable(
                name: "ORD_TableSessions",
                schema: "orders");

            migrationBuilder.DropIndex(
                name: "IX_ORD_Orders_TenantId_TableSessionId",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "TableId",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "TableSessionId",
                schema: "orders",
                table: "ORD_Orders");
        }
    }
}
