using CoreKit.Delivery.Persistence;
using CoreKit.Orders.Persistence;
using CoreKit.Store.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// C1/H1 legacy-seeded migration proof (D-148): migrate Store+Orders to
/// their pre-extraction shape, seed legacy delivery values (branch
/// delivery columns, rider columns, delivery FulfillmentStatus strings,
/// delivery fulfilment history), then run the extraction migrations in
/// startup order (Delivery Initial backfill, then the Store/Orders
/// column drops) with NO tenant/system GUC on the migration connection.
/// Asserts the backfill landed, legacy order values were normalized to
/// the pickup placeholder (the pickup-only enum can parse every row),
/// migrated history was removed exactly once, and pickup history
/// survived. Same D-062 gate as the rest of the suite: no server and
/// no server = explicit NOT EXECUTED failure (PostgresGate), never a silent pass.
/// Note: if the migration role is a superuser/BYPASSRLS owner, RLS does
/// not bind it and the H1 leg is proven by the SQL-order unit pins
/// instead; the C1 normalization is proven here regardless.
/// </summary>
public sealed class DeliveryExtractionMigrationTests
{
    private const string PreExtractionStore = "20261209184727_AddStorefrontConfigDomainsAndDeliveryPolygons";
    private const string PreExtractionOrders = "20261209112156_AddOrderServiceChargeSnapshots";

    [Fact]
    public async Task Legacy_delivery_rows_survive_extraction_migrations()
    {
        var required = string.Equals(
            Environment.GetEnvironmentVariable("COREKIT_REQUIRE_POSTGRES"), "1",
            StringComparison.OrdinalIgnoreCase);
        var baseConnection = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            if (required)
                throw new InvalidOperationException(
                    "COREKIT_REQUIRE_POSTGRES=1 is set but ConnectionStrings__Default is not configured.");
            throw Support.PostgresGate.NotExecuted();
        }

        var databaseName = "corekit_pgsec_legacy_" + Guid.NewGuid().ToString("N")[..12];
        var server = new NpgsqlConnectionStringBuilder(baseConnection)
        { Database = "postgres", Pooling = false };
        var owner = new NpgsqlConnectionStringBuilder(baseConnection)
        { Database = databaseName }.ConnectionString;

        await using (var connection = new NpgsqlConnection(server.ConnectionString))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand(
                $"CREATE DATABASE \"{databaseName}\"", connection);
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            // Pre-extraction shape.
            await MigrateToAsync<StoreDbContext>(owner,
                StoreDbContext.MigrationsHistoryTable, StoreDbContext.Schema,
                o => new StoreDbContext(o), PreExtractionStore);
            await MigrateToAsync<OrdersDbContext>(owner,
                OrdersDbContext.MigrationsHistoryTable, OrdersDbContext.Schema,
                o => new OrdersDbContext(o), PreExtractionOrders);

            var tenant = Guid.NewGuid();
            var store = Guid.NewGuid();
            var branch = Guid.NewGuid();
            var dispatchedOrder = Guid.NewGuid();
            var deliveredOrder = Guid.NewGuid();
            var takeawayOrder = Guid.NewGuid();
            var rider = Guid.NewGuid();
            const string now = "'2026-12-11T10:00:00Z'";
            var stamp = Guid.NewGuid();

            await using (var connection = new NpgsqlConnection(owner))
            {
                await connection.OpenAsync();
                await using var tx = await connection.BeginTransactionAsync();
                // Seeding itself runs under system scope (FORCE RLS).
                await ExecAsync(connection, tx, "SET LOCAL app.is_system = 'true'");
                await ExecAsync(connection, tx, $"""
                    INSERT INTO store."STO_Stores" ("Id","TenantId","Name","Slug","Status","DefaultCurrency","DefaultLocale","IsPublic","CreatedAtUtc","ConcurrencyStamp")
                    VALUES ('{store}','{tenant}','Legacy','legacy','Active','PKR','en-PK',true,{now},'{stamp}');
                    INSERT INTO store."STO_Branches" ("Id","TenantId","StoreId","Name","Code","Status","Country","Timezone","IsMain","DineInEnabled","TakeawayEnabled","DeliveryEnabled","DeliveryFeeAmount","DeliveryRadiusKm","DeliveryAreaType","WhatsAppOrderingEnabled","CreatedAtUtc","ConcurrencyStamp")
                    VALUES ('{branch}','{tenant}','{store}','Main','main','Active','PK','Asia/Karachi',true,true,true,true,150,5,'radius',true,{now},'{stamp}');
                    INSERT INTO orders."ORD_Orders" ("Id","TenantId","StoreId","BranchId","OrderNumber","Channel","OrderType","OrderStatus","PaymentStatus","FulfillmentStatus","CustomerName","CustomerPhone","DeliveryAddress","Subtotal","DeliveryCharge","Total","Currency","AmountPaid","IdempotencyKey","IdempotencyFingerprint","AssignedRiderUserId","ConcurrencyStamp","CreatedAtUtc","UpdatedAtUtc")
                    VALUES
                      ('{dispatchedOrder}','{tenant}','{store}','{branch}','DK-main-20261211-0001','Website','Delivery','Ready','Unpaid','Dispatched','A','03001234567','House 1',500,150,650,'PKR',0,'legacy-1','fp-1','{rider}','{stamp}',{now},{now}),
                      ('{deliveredOrder}','{tenant}','{store}','{branch}','DK-main-20261211-0002','Website','Delivery','Completed','Paid','Delivered','B','03001234567','House 2',500,150,650,'PKR',650,'legacy-2','fp-2',NULL,'{stamp}',{now},{now}),
                      ('{takeawayOrder}','{tenant}','{store}','{branch}','DK-main-20261211-0003','Staff','Takeaway','Completed','Paid','HandedOver','C','03001234567',NULL,500,0,500,'PKR',500,'legacy-3','fp-3',NULL,'{stamp}',{now},{now});
                    INSERT INTO orders."ORD_OrderStatusHistory" ("Id","OrderId","Kind","FromStatus","ToStatus","FromFulfillmentStatus","ToFulfillmentStatus","ActorKind","CreatedAtUtc")
                    VALUES
                      (gen_random_uuid(),'{dispatchedOrder}','Fulfillment','Ready','Ready','AwaitingDispatch','Dispatched','Staff',{now}),
                      (gen_random_uuid(),'{deliveredOrder}','Fulfillment','Ready','Ready','Dispatched','Delivered','Staff',{now}),
                      (gen_random_uuid(),'{takeawayOrder}','Fulfillment','Ready','Ready','AwaitingPickup','HandedOver','Staff',{now}),
                      (gen_random_uuid(),'{dispatchedOrder}','Status','Confirmed','Preparing','Dispatched',NULL,'Staff',{now});
                    """);
                await tx.CommitAsync();
            }

            // Extraction migrations in startup order, no GUC anywhere.
            await MigrateToAsync<DeliveryDbContext>(owner,
                DeliveryDbContext.MigrationsHistoryTable, DeliveryDbContext.Schema,
                o => new DeliveryDbContext(o), target: null);
            await MigrateToAsync<StoreDbContext>(owner,
                StoreDbContext.MigrationsHistoryTable, StoreDbContext.Schema,
                o => new StoreDbContext(o), target: null);
            await MigrateToAsync<OrdersDbContext>(owner,
                OrdersDbContext.MigrationsHistoryTable, OrdersDbContext.Schema,
                o => new OrdersDbContext(o), target: null);

            await using var verify = new NpgsqlConnection(owner);
            await verify.OpenAsync();
            await using var vtx = await verify.BeginTransactionAsync();
            await ExecAsync(verify, vtx, "SET LOCAL app.is_system = 'true'");

            // C1: no legacy value remains on orders; pickup untouched.
            Assert.Equal("AwaitingPickup", await ScalarAsync(verify, vtx,
                $"SELECT \"FulfillmentStatus\" FROM orders.\"ORD_Orders\" WHERE \"Id\" = '{dispatchedOrder}'"));
            Assert.Equal("AwaitingPickup", await ScalarAsync(verify, vtx,
                $"SELECT \"FulfillmentStatus\" FROM orders.\"ORD_Orders\" WHERE \"Id\" = '{deliveredOrder}'"));
            Assert.Equal("HandedOver", await ScalarAsync(verify, vtx,
                $"SELECT \"FulfillmentStatus\" FROM orders.\"ORD_Orders\" WHERE \"Id\" = '{takeawayOrder}'"));
            // Migrated delivery history gone; pickup + stray-status rows
            // survive with no legacy name in either fulfilment column.
            Assert.Equal(0L, await ScalarAsync(verify, vtx, """
                SELECT count(*) FROM orders."ORD_OrderStatusHistory"
                WHERE "FromFulfillmentStatus" IN ('AwaitingDispatch','Dispatched','Delivered','DeliveryFailed')
                   OR "ToFulfillmentStatus" IN ('AwaitingDispatch','Dispatched','Delivered','DeliveryFailed')
                """));
            Assert.Equal(2L, await ScalarAsync(verify, vtx,
                "SELECT count(*) FROM orders.\"ORD_OrderStatusHistory\""));
            // Backfill: settings + both jobs (status/rider preserved) +
            // both delivery history entries.
            Assert.Equal(1L, await ScalarAsync(verify, vtx, $"""
                SELECT count(*) FROM delivery."DEL_BranchDeliverySettings"
                WHERE "BranchId" = '{branch}' AND "Enabled" AND "FeeAmount" = 150
                """));
            Assert.Equal("Dispatched", await ScalarAsync(verify, vtx,
                $"SELECT \"Status\" FROM delivery.\"DEL_DeliveryJobs\" WHERE \"OrderId\" = '{dispatchedOrder}'"));
            Assert.Equal(rider, await ScalarAsync(verify, vtx,
                $"SELECT \"AssignedRiderUserId\" FROM delivery.\"DEL_DeliveryJobs\" WHERE \"OrderId\" = '{dispatchedOrder}'"));
            Assert.Equal("Delivered", await ScalarAsync(verify, vtx,
                $"SELECT \"Status\" FROM delivery.\"DEL_DeliveryJobs\" WHERE \"OrderId\" = '{deliveredOrder}'"));
            Assert.Equal(2L, await ScalarAsync(verify, vtx,
                "SELECT count(*) FROM delivery.\"DEL_DeliveryHistory\""));
            await vtx.CommitAsync();

            // The pickup-only enum parses every migrated order row.
            var options = new DbContextOptionsBuilder<OrdersDbContext>()
                .UseNpgsql(owner, npgsql => npgsql.MigrationsHistoryTable(
                    OrdersDbContext.MigrationsHistoryTable, OrdersDbContext.Schema))
                .Options;
            await using var orders = new OrdersDbContext(options);
            await using var otx = await orders.Database.BeginTransactionAsync();
            await orders.Database.ExecuteSqlRawAsync("SET LOCAL app.is_system = 'true'");
            var rows = await orders.Orders.IgnoreQueryFilters().AsNoTracking()
                .Include(o => o.History).ToListAsync();
            Assert.Equal(3, rows.Count);
            await otx.CommitAsync();
        }
        finally
        {
            await using var connection = new NpgsqlConnection(server.ConnectionString);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand(
                $"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task MigrateToAsync<TContext>(
        string connectionString, string historyTable, string schema,
        Func<DbContextOptions<TContext>, TContext> factory, string? target)
        where TContext : DbContext
    {
        var options = new DbContextOptionsBuilder<TContext>()
            .UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable(historyTable, schema))
            .Options;
        await using var context = factory(options);
        await context.GetService<IMigrator>().MigrateAsync(target);
    }

    private static async Task ExecAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        return await command.ExecuteScalarAsync();
    }
}
