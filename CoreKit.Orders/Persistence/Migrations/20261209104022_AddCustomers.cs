using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoreKit.Orders.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CustomerId",
                schema: "orders",
                table: "ORD_Orders",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ORD_Customers",
                schema: "orders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    NormalizedPhone = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Notes = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Preferences = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    OrderCount = table.Column<int>(type: "integer", nullable: false),
                    FirstOrderAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastOrderAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ORD_Customers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ORD_CustomerAddresses",
                schema: "orders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CustomerId = table.Column<Guid>(type: "uuid", nullable: false),
                    AddressText = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    DeliveryInstructions = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    IsDefault = table.Column<bool>(type: "boolean", nullable: false),
                    LastUsedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConcurrencyStamp = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ORD_CustomerAddresses", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ORD_CustomerAddresses_ORD_Customers_CustomerId",
                        column: x => x.CustomerId,
                        principalSchema: "orders",
                        principalTable: "ORD_Customers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_Orders_TenantId_CustomerId",
                schema: "orders",
                table: "ORD_Orders",
                columns: new[] { "TenantId", "CustomerId" });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_CustomerAddresses_CustomerId",
                schema: "orders",
                table: "ORD_CustomerAddresses",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_ORD_CustomerAddresses_CustomerId_LastUsedAtUtc",
                schema: "orders",
                table: "ORD_CustomerAddresses",
                columns: new[] { "CustomerId", "LastUsedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_Customers_TenantId_LastOrderAtUtc",
                schema: "orders",
                table: "ORD_Customers",
                columns: new[] { "TenantId", "LastOrderAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ORD_Customers_TenantId_NormalizedPhone",
                schema: "orders",
                table: "ORD_Customers",
                columns: new[] { "TenantId", "NormalizedPhone" },
                unique: true);

            // Backfill for existing orders (A-01, D-131): one customer
            // per distinct (TenantId, CustomerPhone) — name from that
            // phone's most recent order, count/min/max from its orders —
            // then link ORD_Orders.CustomerId, then seed each customer's
            // address book from its distinct trimmed Delivery addresses
            // (default = the most recently used one). PostgreSQL-only
            // SQL, guarded by the provider name (the service's
            // pg_advisory_xact_lock precedent): the SQLite test harness
            // builds schema via EnsureCreated and must never execute it.
            // Orders whose phone was erased by a B-21 erasure (empty
            // phone) are excluded — there is no customer left to derive.
            if (migrationBuilder.ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                migrationBuilder.Sql("""
                    INSERT INTO orders."ORD_Customers" ("Id", "TenantId", "NormalizedPhone", "DisplayName", "Notes", "Preferences", "OrderCount", "FirstOrderAtUtc", "LastOrderAtUtc", "ConcurrencyStamp", "CreatedAtUtc", "UpdatedAtUtc")
                    SELECT gen_random_uuid(), o."TenantId", o."CustomerPhone",
                      (SELECT o2."CustomerName" FROM orders."ORD_Orders" o2
                        WHERE o2."TenantId" = o."TenantId" AND o2."CustomerPhone" = o."CustomerPhone"
                        ORDER BY o2."CreatedAtUtc" DESC, o2."Id" DESC LIMIT 1),
                      NULL, NULL, COUNT(*), MIN(o."CreatedAtUtc"), MAX(o."CreatedAtUtc"),
                      gen_random_uuid(), MAX(o."CreatedAtUtc"), NULL
                    FROM orders."ORD_Orders" o
                    WHERE o."CustomerPhone" <> ''
                    GROUP BY o."TenantId", o."CustomerPhone";
                    """);
                migrationBuilder.Sql("""
                    UPDATE orders."ORD_Orders" o SET "CustomerId" = c."Id"
                    FROM orders."ORD_Customers" c
                    WHERE c."TenantId" = o."TenantId" AND c."NormalizedPhone" = o."CustomerPhone"
                      AND o."CustomerId" IS NULL;
                    """);
                migrationBuilder.Sql("""
                    INSERT INTO orders."ORD_CustomerAddresses" ("Id", "CustomerId", "AddressText", "DeliveryInstructions", "IsDefault", "LastUsedAtUtc", "ConcurrencyStamp", "CreatedAtUtc", "UpdatedAtUtc")
                    SELECT gen_random_uuid(), agg."CustomerId", agg."AddressText",
                      (SELECT o2."DeliveryInstructions" FROM orders."ORD_Orders" o2
                        WHERE o2."CustomerId" = agg."CustomerId" AND btrim(o2."DeliveryAddress") = agg."AddressText"
                        ORDER BY o2."CreatedAtUtc" DESC, o2."Id" DESC LIMIT 1),
                      agg."AddressText" = (SELECT btrim(o4."DeliveryAddress") FROM orders."ORD_Orders" o4
                        WHERE o4."CustomerId" = agg."CustomerId" AND o4."DeliveryAddress" IS NOT NULL AND btrim(o4."DeliveryAddress") <> ''
                        ORDER BY o4."CreatedAtUtc" DESC, o4."Id" DESC LIMIT 1),
                      agg."LastUsedAtUtc", gen_random_uuid(), agg."LastUsedAtUtc", NULL
                    FROM (
                      SELECT o."CustomerId" AS "CustomerId", btrim(o."DeliveryAddress") AS "AddressText", MAX(o."CreatedAtUtc") AS "LastUsedAtUtc"
                      FROM orders."ORD_Orders" o
                      WHERE o."CustomerId" IS NOT NULL AND o."OrderType" = 'Delivery'
                        AND o."DeliveryAddress" IS NOT NULL AND btrim(o."DeliveryAddress") <> ''
                      GROUP BY o."CustomerId", btrim(o."DeliveryAddress")
                    ) agg;
                    """);
            }

            // RLS go-live gate (D-033/D-131): the module ships its RLS
            // policies in the same migration that creates its tables
            // (the module-owns-its-policies rule). ORD_Customers is
            // classification (a) tenant-direct, so its policy is the
            // ORD_Orders predicate shape verbatim; ORD_CustomerAddresses
            // is classification (b) child via parent, so its policy is
            // the ORD_OrderItems EXISTS-over-parent shape over
            // ORD_Customers. This takes the forced-RLS total 49 → 51.
            // Runtime stays gated by Access:Rls:Enabled (default false),
            // exactly as the other policy migrations. Policies are not
            // EF-modeled, so the model snapshot does not change for this
            // part. Down drops the policies first.
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_Customers\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_Customers\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_Customers"
                  FOR ALL
                  USING (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                  WITH CHECK (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR "TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid);
                """);
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_CustomerAddresses\" ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_CustomerAddresses\" FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("""
                CREATE POLICY tenant_isolation ON orders."ORD_CustomerAddresses"
                  FOR ALL
                  USING (EXISTS (
                SELECT 1 FROM orders."ORD_Customers" p
                WHERE p."Id" = "CustomerId"
                AND (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                ))
                  WITH CHECK (EXISTS (
                SELECT 1 FROM orders."ORD_Customers" p
                WHERE p."Id" = "CustomerId"
                AND (current_setting('app.is_system', true) = 'true'
                OR current_setting('app.is_platform_admin', true) = 'true'
                OR p."TenantId" = nullif(current_setting('app.current_tenant_id', true), '')::uuid)
                ));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_CustomerAddresses\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_CustomerAddresses\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_CustomerAddresses\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.Sql("DROP POLICY IF EXISTS tenant_isolation ON orders.\"ORD_Customers\";");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_Customers\" NO FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE orders.\"ORD_Customers\" DISABLE ROW LEVEL SECURITY;");

            migrationBuilder.DropTable(
                name: "ORD_CustomerAddresses",
                schema: "orders");

            migrationBuilder.DropTable(
                name: "ORD_Customers",
                schema: "orders");

            migrationBuilder.DropIndex(
                name: "IX_ORD_Orders_TenantId_CustomerId",
                schema: "orders",
                table: "ORD_Orders");

            migrationBuilder.DropColumn(
                name: "CustomerId",
                schema: "orders",
                table: "ORD_Orders");
        }
    }
}
