using CoreKit.Printing.Persistence;
using CoreKit.Store.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CoreKit.PostgresSecurity.Tests;

/// <summary>
/// Printing extraction migration proof (D-173), both owner-database
/// states, on a scratch database (never the owner/live DB):
/// (A) 20261219181624_AddBranchPrintSettings WAS applied and branches
/// carry configured policy — Printing Initial backfills exactly the
/// non-default branches (values exact, no duplicates on re-run), then
/// the Store drop migration removes the four columns and the values
/// survive in printing.PRN_BranchPrintSettings with RLS ENABLE+FORCE.
/// (B) The print-settings migration was NEVER applied (no columns) —
/// Printing Initial is a clean no-op backfill and the Store sequence
/// through the drop nets clean. Apply order is Printing before
/// Store, mirroring StartupComposition/scripts/migrate.sh. Same
/// D-062 gate as the rest of the suite.
/// </summary>
public sealed class PrintingExtractionMigrationTests
{
    private const string PrintColumnsApplied = "20261219181624_AddBranchPrintSettings";
    private const string BeforePrintColumns = "20261217220000_PlatformScopeRlsLegStore";

    [Fact]
    public async Task Configured_policy_backfills_then_store_columns_drop()
    {
        await WithScratchAsync(async owner =>
        {
            await MigrateToAsync<StoreDbContext>(owner,
                StoreDbContext.MigrationsHistoryTable, StoreDbContext.Schema,
                o => new StoreDbContext(o), PrintColumnsApplied);

            var tenant = Guid.NewGuid();
            var store = Guid.NewGuid();
            var defaultBranch = Guid.NewGuid();
            var configuredBranch = Guid.NewGuid();
            var footerOnlyBranch = Guid.NewGuid();
            const string now = "'2026-12-20T10:00:00Z'";
            var stamp = Guid.NewGuid();

            await ExecAsync(owner, $"""
                INSERT INTO store."STO_Stores" ("Id","TenantId","Name","Slug","Status","DefaultCurrency","DefaultLocale","IsPublic","CreatedAtUtc","ConcurrencyStamp")
                VALUES ('{store}','{tenant}','Legacy','legacy','Active','PKR','en-PK',true,{now},'{stamp}');
                INSERT INTO store."STO_Branches" ("Id","TenantId","StoreId","Name","Code","Status","Country","Timezone","IsMain","DineInEnabled","TakeawayEnabled","WhatsAppOrderingEnabled","ReceiptPrintingEnabled","KitchenPrintingEnabled","ShowLogoOnReceipt","ReceiptFooterText","CreatedAtUtc","ConcurrencyStamp")
                VALUES
                  ('{defaultBranch}','{tenant}','{store}','Default','default','Active','PK','Asia/Karachi',true,true,true,true,true,true,true,NULL,{now},'{stamp}'),
                  ('{configuredBranch}','{tenant}','{store}','Configured','configured','Active','PK','Asia/Karachi',false,true,true,true,false,true,false,'Visit again!',{now},'{stamp}'),
                  ('{footerOnlyBranch}','{tenant}','{store}','Footer','footer','Active','PK','Asia/Karachi',false,true,true,true,true,true,true,'Shukriya',{now},'{stamp}');
                """);

            // Printing FIRST (backfill), then Store (drop).
            await MigrateToAsync<PrintingDbContext>(owner,
                PrintingDbContext.MigrationsHistoryTable, PrintingDbContext.Schema,
                o => new PrintingDbContext(o), target: null);
            // Re-run is a no-op: no duplicates, no overwrite.
            await MigrateToAsync<PrintingDbContext>(owner,
                PrintingDbContext.MigrationsHistoryTable, PrintingDbContext.Schema,
                o => new PrintingDbContext(o), target: null);
            await MigrateToAsync<StoreDbContext>(owner,
                StoreDbContext.MigrationsHistoryTable, StoreDbContext.Schema,
                o => new StoreDbContext(o), target: null);

            // Exactly the two non-default branches backfilled, exact values.
            Assert.Equal(2L, await ScalarAsync(owner,
                """SELECT count(*) FROM printing."PRN_BranchPrintSettings" """));
            Assert.Equal(0L, await ScalarAsync(owner, $"""
                SELECT count(*) FROM printing."PRN_BranchPrintSettings"
                WHERE "BranchId" = '{defaultBranch}'
                """));
            Assert.Equal(false, await ScalarAsync(owner, $"""
                SELECT "ReceiptPrintingEnabled" FROM printing."PRN_BranchPrintSettings"
                WHERE "BranchId" = '{configuredBranch}'
                """));
            Assert.Equal(false, await ScalarAsync(owner, $"""
                SELECT "ShowLogoOnReceipt" FROM printing."PRN_BranchPrintSettings"
                WHERE "BranchId" = '{configuredBranch}'
                """));
            Assert.Equal("Visit again!", await ScalarAsync(owner, $"""
                SELECT "ReceiptFooterText" FROM printing."PRN_BranchPrintSettings"
                WHERE "BranchId" = '{configuredBranch}'
                """));
            Assert.Equal("Shukriya", await ScalarAsync(owner, $"""
                SELECT "ReceiptFooterText" FROM printing."PRN_BranchPrintSettings"
                WHERE "BranchId" = '{footerOnlyBranch}'
                """));

            // Store columns gone.
            Assert.Equal(0L, await ScalarAsync(owner, """
                SELECT count(*) FROM information_schema.columns
                WHERE table_schema = 'store' AND table_name = 'STO_Branches'
                  AND column_name IN ('ReceiptPrintingEnabled','KitchenPrintingEnabled',
                                      'ShowLogoOnReceipt','ReceiptFooterText')
                """));

            // RLS ENABLE+FORCE + tenant_isolation policy on both tables.
            Assert.Equal(2L, await ScalarAsync(owner, """
                SELECT count(*) FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = 'printing'
                  AND c.relname IN ('PRN_BranchPrintSettings','PRN_PrintingAuditLogs')
                  AND c.relrowsecurity AND c.relforcerowsecurity
                """));
            Assert.Equal(2L, await ScalarAsync(owner, """
                SELECT count(*) FROM pg_policies
                WHERE schemaname = 'printing' AND policyname = 'tenant_isolation'
                """));
        });
    }

    [Fact]
    public async Task Never_applied_print_columns_migrate_clean()
    {
        await WithScratchAsync(async owner =>
        {
            await MigrateToAsync<StoreDbContext>(owner,
                StoreDbContext.MigrationsHistoryTable, StoreDbContext.Schema,
                o => new StoreDbContext(o), BeforePrintColumns);

            // No print columns exist in this state.
            Assert.Equal(0L, await ScalarAsync(owner, """
                SELECT count(*) FROM information_schema.columns
                WHERE table_schema = 'store' AND table_name = 'STO_Branches'
                  AND column_name = 'ReceiptPrintingEnabled'
                """));

            await MigrateToAsync<PrintingDbContext>(owner,
                PrintingDbContext.MigrationsHistoryTable, PrintingDbContext.Schema,
                o => new PrintingDbContext(o), target: null);
            Assert.Equal(0L, await ScalarAsync(owner,
                """SELECT count(*) FROM printing."PRN_BranchPrintSettings" """));

            // Store through AddBranchPrintSettings + the drop nets clean.
            await MigrateToAsync<StoreDbContext>(owner,
                StoreDbContext.MigrationsHistoryTable, StoreDbContext.Schema,
                o => new StoreDbContext(o), target: null);
            Assert.Equal(0L, await ScalarAsync(owner, """
                SELECT count(*) FROM information_schema.columns
                WHERE table_schema = 'store' AND table_name = 'STO_Branches'
                  AND column_name IN ('ReceiptPrintingEnabled','KitchenPrintingEnabled',
                                      'ShowLogoOnReceipt','ReceiptFooterText')
                """));
        });
    }

    private static async Task WithScratchAsync(Func<string, Task> body)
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

        var databaseName = "corekit_pgsec_printing_" + Guid.NewGuid().ToString("N")[..12];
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
            await body(owner);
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

    private static async Task ExecAsync(string owner, string sql)
    {
        await using var connection = new NpgsqlConnection(owner);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand(
            "SET LOCAL app.is_system = 'true'", connection, tx))
            await set.ExecuteNonQueryAsync();
        await using var command = new NpgsqlCommand(sql, connection, tx);
        await command.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    private static async Task<object?> ScalarAsync(string owner, string sql)
    {
        await using var connection = new NpgsqlConnection(owner);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand(
            "SET LOCAL app.is_system = 'true'", connection, tx))
            await set.ExecuteNonQueryAsync();
        await using var command = new NpgsqlCommand(sql, connection, tx);
        var value = await command.ExecuteScalarAsync();
        await tx.CommitAsync();
        return value;
    }
}
