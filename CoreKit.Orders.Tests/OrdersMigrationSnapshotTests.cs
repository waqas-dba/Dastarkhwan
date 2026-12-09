using CoreKit.Orders.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace CoreKit.Orders.Tests;

/// <summary>
/// Persistence facts (design §9), mirroring CatalogMigrationSnapshotTests: the
/// committed Orders migration snapshot stays faithful to the live
/// OrdersDbContext model, and the schema backstops the Orders rules depend on
/// are present in BOTH models — the orders schema with its six ORD_* tables,
/// the (TenantId, IdempotencyKey) and (TenantId, OrderNumber) unique indexes,
/// numeric(18,2) money (the D-100 standard), the ConcurrencyStamp token, and
/// the fail-closed tenant query filter on the tenant-root aggregate only
/// (children carry none — the grandchild discipline). Entities are located by
/// TABLE name so the facts pin the persisted shape, not class names. The live
/// model is read through IDesignTimeModel — the read-optimized runtime model
/// strips design-time metadata (D-070).
/// COMPILE-VERIFIED ONLY — first executed verdict is CI.
/// </summary>
public sealed class OrdersMigrationSnapshotTests
{
    private static readonly string[] OrdersTables =
    {
        "ORD_Orders", "ORD_OrderItems", "ORD_OrderItemModifiers",
        "ORD_OrderStatusHistory", "ORD_OrderPayments", "ORD_OrderCounters"
    };

    [Fact]
    public void TheCommittedSnapshotMatchesTheLiveModel()
    {
        Assert.Equal(TableShape(BuildSnapshotModel()), TableShape(BuildLiveModel()));
    }

    [Fact]
    public void TheOrdersSchemaCarriesExactlyTheSixOrdTables()
    {
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveModel() })
        {
            var tables = model.GetEntityTypes()
                .Where(t => t.GetTableName() is not null)
                .Select(t => (Schema: t.GetSchema() ?? OrdersDbContext.Schema, Table: t.GetTableName()!))
                .ToArray();
            Assert.All(tables, t => Assert.Equal("orders", t.Schema));
            Assert.Equal(OrdersTables.OrderBy(x => x, StringComparer.Ordinal),
                tables.Select(t => t.Table).OrderBy(x => x, StringComparer.Ordinal));
        }
    }

    [Fact]
    public void Orders_HaveTheIdempotencyAndOrderNumberUniqueIndexes()
    {
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveModel() })
        {
            var orders = ByTable(model, "ORD_Orders");
            Assert.Contains(orders.GetIndexes(), i => i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "TenantId", "IdempotencyKey" }));
            Assert.Contains(orders.GetIndexes(), i => i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "TenantId", "OrderNumber" }));

            // Payment recording is idempotency-keyed per order (§14).
            var payments = ByTable(model, "ORD_OrderPayments");
            Assert.Contains(payments.GetIndexes(), i => i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "OrderId", "IdempotencyKey" }));

            // The per-branch per-day counter is keyed by its natural key (§14).
            var counters = ByTable(model, "ORD_OrderCounters");
            Assert.Equal(new[] { "TenantId", "BranchId", "BusinessDate" },
                counters.FindPrimaryKey()!.Properties.Select(p => p.Name).ToArray());
        }
    }

    [Fact]
    public void MoneyColumnsAreNumeric18_2()
    {
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveModel() })
        {
            AssertMoney(model, "ORD_Orders", "Subtotal", "DeliveryCharge", "Total", "AmountPaid");
            AssertMoney(model, "ORD_OrderItems", "UnitPrice", "LineTotal");
            AssertMoney(model, "ORD_OrderItemModifiers", "PriceDelta");
            AssertMoney(model, "ORD_OrderPayments", "Amount");
        }
    }

    private static void AssertMoney(IModel model, string table, params string[] properties)
    {
        var entity = ByTable(model, table);
        foreach (var name in properties)
        {
            var property = entity.FindProperty(name);
            Assert.NotNull(property);
            Assert.Equal(18, property!.GetPrecision());
            Assert.Equal(2, property.GetScale());
        }
    }

    [Fact]
    public void TheOrderAggregateCarriesTheConcurrencyToken()
    {
        var orders = ByTable(BuildLiveModel(), "ORD_Orders");
        var stamp = orders.FindProperty("ConcurrencyStamp");
        Assert.NotNull(stamp);
        Assert.True(stamp!.IsConcurrencyToken);
    }

    [Fact]
    public void TenantOwnedAggregates_HaveFailClosedQueryFilters_AndChildrenHaveNone()
    {
        var model = BuildLiveModel();

        // Tenant-direct (classification (a), §9): the order root carries the
        // fail-closed tenant filter.
        Assert.NotEmpty(ByTable(model, "ORD_Orders").GetDeclaredQueryFilters());

        // Child via parent (classification (c)): no filter of their own —
        // reached only through the filtered parent. ORD_OrderCounters is
        // classification (a) by key, not by filter: it carries NO query filter
        // by design (the DbContext says so explicitly) because it is reached
        // only inside the creation transaction with an explicit tenant — the
        // public plane has no ambient tenant — and its PK is the
        // tenant+branch+date triple itself.
        foreach (var table in new[] { "ORD_OrderItems", "ORD_OrderItemModifiers", "ORD_OrderStatusHistory", "ORD_OrderPayments", "ORD_OrderCounters" })
            Assert.Empty(ByTable(model, table).GetDeclaredQueryFilters());
    }

    [Fact]
    public void EnumsAreStoredAsStrings()
    {
        // House convention (§9): enums HasConversion<string>(). The length is
        // 16 for most, but 24 for OrderStatus: "PendingConfirmation" is 17
        // characters and a varchar(16) column would reject it at insert (the
        // DbContext records this explicitly).
        var orders = ByTable(BuildLiveModel(), "ORD_Orders");
        foreach (var (name, length) in new[]
        {
            ("Channel", 16), ("OrderType", 16), ("OrderStatus", 24),
            ("PaymentStatus", 16), ("FulfillmentStatus", 16)
        })
        {
            var property = orders.FindProperty(name);
            Assert.NotNull(property);
            Assert.Equal(typeof(string), property!.GetProviderClrType() ?? property.ClrType);
            Assert.Equal(length, property.GetMaxLength());
        }
    }

    private static IEntityType ByTable(IModel model, string table)
    {
        var entity = model.GetEntityTypes().SingleOrDefault(t => t.GetTableName() == table);
        Assert.NotNull(entity);
        return entity!;
    }

    /// <summary>Every mapped table with its columns, independent of the database provider's store types.</summary>
    private static Dictionary<string, string[]> TableShape(IModel model)
        => model.GetEntityTypes()
            .Where(t => t.GetTableName() is not null)
            .ToDictionary(
                t => t.GetTableName()!,
                t => t.GetProperties()
                    .Select(p => p.GetColumnName()!)
                    .OrderBy(c => c, StringComparer.Ordinal)
                    .ToArray(),
                StringComparer.Ordinal);

    private static IModel BuildSnapshotModel()
    {
        var options = new DbContextOptionsBuilder<OrdersDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new OrdersDbContext(options);
        var migrationsAssembly = db.GetService<IMigrationsAssembly>();
        return migrationsAssembly.ModelSnapshot!.Model;
    }

    private static IModel BuildLiveModel()
    {
        var options = new DbContextOptionsBuilder<OrdersDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new OrdersDbContext(options);
        // IDesignTimeModel: the full (non-read-optimized) model, which carries the
        // index filters and check metadata the runtime model strips (D-070).
        return db.GetService<IDesignTimeModel>().Model;
    }
}
