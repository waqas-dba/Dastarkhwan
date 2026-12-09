using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPrepNotesAndDataErasureLog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PrepNotes",
                schema: "orders",
                table: "ORD_OrderItems",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ORD_DataErasureLogs",
                schema: "orders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    OrdersAnonymised = table.Column<int>(type: "integer", nullable: false),
                    TableSessionsAnonymised = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ErasedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ORD_DataErasureLogs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_DataErasureLogs_TenantId_ErasedAtUtc",
                schema: "orders",
                table: "ORD_DataErasureLogs",
                columns: new[] { "TenantId", "ErasedAtUtc" });

            // RLS go-live gate (D-033/D-128): the module ships its RLS policy
            // in the same migration that creates its table (the module-owns-
            // its-policies rule). ORD_DataErasureLogs is classification
            // (a) tenant-direct (TenantId on the row), so its policy is the
            // ORD_Orders predicate shape verbatim. This takes the forced-RLS
            // total 47 → 48. Runtime stays gated by Access:Rls:Enabled
            // (default false), exactly as the other policy migrations.
            // Policies are not EF-modeled, so the model snapshot does not
            // change for this part. Down drops the policy first.
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_DataErasureLogs\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_DataErasureLogs\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_DataErasureLogs"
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
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_DataErasureLogs\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_DataErasureLogs\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_DataErasureLogs\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.DropTable(
                name: "ORD_DataErasureLogs",
                schema: "orders");

            migrationBuilder.DropColumn(
                name: "PrepNotes",
                schema: "orders",
                table: "ORD_OrderItems");
        }
    }
}
