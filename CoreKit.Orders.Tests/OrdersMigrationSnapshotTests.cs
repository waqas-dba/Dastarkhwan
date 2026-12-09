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
/// are present in BOTH models — the orders schema with its nine ORD_* tables,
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
        "ORD_OrderStatusHistory", "ORD_OrderPayments", "ORD_OrderCounters",
        "ORD_OrderNotifications", "ORD_TableSessions",
        // D-124 (B-06): the per-user notification reads table.
        "ORD_OrderNotificationReads",
        // D-128 (B-21(a)): the data-erasure audit log.
        "ORD_DataErasureLogs",
        // D-131 (A-01): the customer record and its address book.
        "ORD_Customers", "ORD_CustomerAddresses"
    };

    [Fact]
    public void TheCommittedSnapshotMatchesTheLiveModel()
    {
        Assert.Equal(TableShape(BuildSnapshotModel()), TableShape(BuildLiveModel()));
    }

    [Fact]
    public void TheCommittedSnapshotMatchesTheLiveModelFacets()
    {
        // N-12: TableShape compares only table/column NAMES, so the most
        // consequential drift class — a changed column type, length,
        // precision/scale, required-ness, index uniqueness/filter or check
        // constraint — would pass green. This companion compares those facets.
        // The live model is built through the Npgsql provider (no connection
        // is opened) so its computed store types are the same dialect the
        // snapshot's scaffolded column types are written in.
        Assert.Equal(FacetShape(BuildSnapshotModel()), FacetShape(BuildLiveFacetModel()));
    }

    [Fact]
    public void TheOrdersSchemaCarriesExactlyTheTwelveOrdTables()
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
            AssertMoney(model, "ORD_Orders", "Subtotal", "DeliveryCharge", "Total", "AmountPaid",
                // D-118: the discount/tax money snapshots carry the same standard.
                "DiscountValue", "DiscountAmount", "TaxAmount",
                // D-133 (A-05): the service-charge amount snapshot likewise.
                "ServiceChargeAmount");
            AssertMoney(model, "ORD_OrderItems", "UnitPrice", "LineTotal");
            AssertMoney(model, "ORD_OrderItemModifiers", "PriceDelta");
            AssertMoney(model, "ORD_OrderPayments", "Amount");
        }
    }

    [Fact]
    public void MoneySnapshotColumnsCarryTheirFacets()
    {
        // D-118 (F1), the N-12 lesson applied to the new columns in BOTH
        // models: DiscountType is string-stored at length 16 ("FixedAmount"
        // is the longest member), DiscountReason is a nullable 500, and
        // TaxRatePercent is a percentage — numeric(5,2), not money.
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveModel() })
        {
            var orders = ByTable(model, "ORD_Orders");

            var discountType = orders.FindProperty("DiscountType");
            Assert.NotNull(discountType);
            Assert.Equal(typeof(string), discountType!.GetProviderClrType() ?? discountType.ClrType);
            Assert.Equal(16, discountType.GetMaxLength());
            Assert.False(discountType.IsNullable);

            var reason = orders.FindProperty("DiscountReason");
            Assert.NotNull(reason);
            Assert.Equal(500, reason!.GetMaxLength());
            Assert.True(reason.IsNullable);

            var taxRate = orders.FindProperty("TaxRatePercent");
            Assert.NotNull(taxRate);
            Assert.Equal(5, taxRate!.GetPrecision());
            Assert.Equal(2, taxRate.GetScale());
            Assert.False(taxRate.IsNullable);

            // D-133 (A-05): the service-charge rate snapshot carries the
            // tax rate's facets — a percentage, numeric(5,2), NOT NULL.
            var serviceChargeRate = orders.FindProperty("ServiceChargeRatePercent");
            Assert.NotNull(serviceChargeRate);
            Assert.Equal(5, serviceChargeRate!.GetPrecision());
            Assert.Equal(2, serviceChargeRate.GetScale());
            Assert.False(serviceChargeRate.IsNullable);
        }
    }

    [Fact]
    public void NotificationTableCarriesItsFacets()
    {
        // D-119 (F3), the N-12 lesson applied to the new table in BOTH
        // models: the kind/channel/type enums are string-stored at length
        // 16 ("OrderCancelled" is the longest kind, 14), the order number
        // matches ORD_Orders' 128, Total is D-100 money, and the
        // (TenantId, ReadAtUtc, CreatedAtUtc) index serves the unread
        // count + inbox list.
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveModel() })
        {
            var notifications = ByTable(model, "ORD_OrderNotifications");

            foreach (var name in new[] { "Kind", "Channel", "OrderType" })
            {
                var property = notifications.FindProperty(name);
                Assert.NotNull(property);
                Assert.Equal(typeof(string), property!.GetProviderClrType() ?? property.ClrType);
                Assert.Equal(16, property.GetMaxLength());
                Assert.False(property.IsNullable);
            }

            var number = notifications.FindProperty("OrderNumber");
            Assert.NotNull(number);
            Assert.Equal(128, number!.GetMaxLength());
            Assert.False(number.IsNullable);

            var total = notifications.FindProperty("Total");
            Assert.NotNull(total);
            Assert.Equal(18, total!.GetPrecision());
            Assert.Equal(2, total.GetScale());

            var currency = notifications.FindProperty("Currency");
            Assert.NotNull(currency);
            Assert.Equal(3, currency!.GetMaxLength());

            var readAt = notifications.FindProperty("ReadAtUtc");
            Assert.NotNull(readAt);
            Assert.True(readAt!.IsNullable);

            Assert.Contains(notifications.GetIndexes(), i => !i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(
                    new[] { "TenantId", "ReadAtUtc", "CreatedAtUtc" }));
        }
    }

    [Fact]
    public void TableSessionTableAndOrderLinkCarryTheirFacets()
    {
        // D-121 (F5), the N-12 lesson applied to the new table + link
        // columns in BOTH models: Status is string-stored at length 16
        // ("BillRequested" is the longest member, 13), the customer fields
        // match the order columns' lengths (name 160, phone 20), the
        // cancel reason is a nullable 500, and the live-session uniqueness
        // backstop is a PARTIAL unique index on (TenantId, TableId) over
        // the two live statuses. ORD_Orders gains the nullable session
        // link plus its (TenantId, TableSessionId) read index.
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveModel() })
        {
            var sessions = ByTable(model, "ORD_TableSessions");

            var status = sessions.FindProperty("Status");
            Assert.NotNull(status);
            Assert.Equal(typeof(string), status!.GetProviderClrType() ?? status.ClrType);
            Assert.Equal(16, status.GetMaxLength());
            Assert.False(status.IsNullable);

            var name = sessions.FindProperty("CustomerName");
            Assert.NotNull(name);
            Assert.Equal(160, name!.GetMaxLength());
            Assert.True(name.IsNullable);

            var phone = sessions.FindProperty("CustomerPhone");
            Assert.NotNull(phone);
            Assert.Equal(20, phone!.GetMaxLength());
            Assert.True(phone.IsNullable);

            var reason = sessions.FindProperty("CancelReason");
            Assert.NotNull(reason);
            Assert.Equal(500, reason!.GetMaxLength());
            Assert.True(reason.IsNullable);

            Assert.Contains(sessions.GetIndexes(), i => i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "TenantId", "TableId" })
                && i.GetFilter() is not null && i.GetFilter()!.Contains("BillRequested"));
            Assert.Contains(sessions.GetIndexes(), i => !i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(
                    new[] { "TenantId", "BranchId", "Status" }));
            Assert.Contains(sessions.GetIndexes(), i => !i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(
                    new[] { "TenantId", "TableId", "Status" }));

            var orders = ByTable(model, "ORD_Orders");
            foreach (var link in new[] { "TableSessionId", "TableId" })
            {
                var property = orders.FindProperty(link);
                Assert.NotNull(property);
                // Nullable Guid columns carry ClrType Guid? (the Tenant
                // suite's facet pattern); IsNullable pins the same fact.
                Assert.Equal(typeof(Guid?), property!.ClrType);
                Assert.True(property.IsNullable);
            }
            Assert.Contains(orders.GetIndexes(), i => !i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(
                    new[] { "TenantId", "TableSessionId" }));
        }
    }

    [Fact]
    public void DeliveryAssignmentAndGeoColumnsCarryTheirFacets()
    {
        // D-120 (F4), the N-12 lesson applied to the new columns in BOTH
        // models: all six are nullable; the geo snapshots mirror Store's
        // branch-marker precisions (latitude numeric(8,6), longitude
        // numeric(9,6)) and the computed distance is numeric(18,2).
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveModel() })
        {
            var orders = ByTable(model, "ORD_Orders");

            foreach (var name in new[] { "AssignedRiderUserId", "AssignedRiderByUserId" })
            {
                var rider = orders.FindProperty(name);
                Assert.NotNull(rider);
                // Nullable Guid columns carry ClrType Guid? (see above).
                Assert.Equal(typeof(Guid?), rider!.ClrType);
                Assert.True(rider.IsNullable);
            }

            var assignedAt = orders.FindProperty("AssignedRiderAtUtc");
            Assert.NotNull(assignedAt);
            Assert.True(assignedAt!.IsNullable);

            var latitude = orders.FindProperty("DeliveryLatitude");
            Assert.NotNull(latitude);
            Assert.Equal(8, latitude!.GetPrecision());
            Assert.Equal(6, latitude.GetScale());
            Assert.True(latitude.IsNullable);

            var longitude = orders.FindProperty("DeliveryLongitude");
            Assert.NotNull(longitude);
            Assert.Equal(9, longitude!.GetPrecision());
            Assert.Equal(6, longitude.GetScale());
            Assert.True(longitude.IsNullable);

            var distance = orders.FindProperty("DeliveryDistanceKm");
            Assert.NotNull(distance);
            Assert.Equal(18, distance!.GetPrecision());
            Assert.Equal(2, distance.GetScale());
            Assert.True(distance.IsNullable);
        }
    }

    [Fact]
    public void CustomerTablesAndOrderLinkCarryTheirFacets()
    {
        // A-01 (D-131), the N-12 lesson applied to the new tables in
        // BOTH models: the phone matches the order column's 20, the
        // name its 160, notes/preferences/address/instructions are
        // 1000; the (TenantId, NormalizedPhone) UNIQUE index is the
        // upsert arbitrator and carries its PINNED name (the placement
        // catch identifies violations by it); both entities carry the
        // concurrency token; ORD_Orders gains the nullable plain-value
        // CustomerId plus its (TenantId, CustomerId) read index.
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveModel() })
        {
            var customers = ByTable(model, "ORD_Customers");

            var phone = customers.FindProperty("NormalizedPhone");
            Assert.NotNull(phone);
            Assert.Equal(20, phone!.GetMaxLength());
            Assert.False(phone.IsNullable);

            var name = customers.FindProperty("DisplayName");
            Assert.NotNull(name);
            Assert.Equal(160, name!.GetMaxLength());
            Assert.False(name.IsNullable);

            foreach (var field in new[] { "Notes", "Preferences" })
            {
                var property = customers.FindProperty(field);
                Assert.NotNull(property);
                Assert.Equal(1000, property!.GetMaxLength());
                Assert.True(property.IsNullable);
            }

            Assert.True(customers.FindProperty("ConcurrencyStamp")!.IsConcurrencyToken);
            Assert.Contains(customers.GetIndexes(), i => i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "TenantId", "NormalizedPhone" })
                && i.GetDatabaseName() == "IX_ORD_Customers_TenantId_NormalizedPhone");
            Assert.Contains(customers.GetIndexes(), i => !i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "TenantId", "LastOrderAtUtc" }));

            var addresses = ByTable(model, "ORD_CustomerAddresses");
            var text = addresses.FindProperty("AddressText");
            Assert.NotNull(text);
            Assert.Equal(1000, text!.GetMaxLength());
            Assert.False(text.IsNullable);
            var instructions = addresses.FindProperty("DeliveryInstructions");
            Assert.NotNull(instructions);
            Assert.Equal(1000, instructions!.GetMaxLength());
            Assert.True(instructions.IsNullable);
            Assert.True(addresses.FindProperty("ConcurrencyStamp")!.IsConcurrencyToken);
            Assert.Contains(addresses.GetIndexes(), i => !i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "CustomerId" }));
            Assert.Contains(addresses.GetIndexes(), i => !i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "CustomerId", "LastUsedAtUtc" }));

            var orders = ByTable(model, "ORD_Orders");
            var link = orders.FindProperty("CustomerId");
            Assert.NotNull(link);
            Assert.Equal(typeof(Guid?), link!.ClrType);
            Assert.True(link.IsNullable);
            Assert.Contains(orders.GetIndexes(), i => !i.IsUnique
                && i.Properties.Select(p => p.Name).SequenceEqual(new[] { "TenantId", "CustomerId" }));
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
        // fail-closed tenant filter. So does the staff notification inbox
        // (D-119): it is tenant-direct like the order root, NOT a child via
        // parent — it is listed and counted directly, per tenant.
        Assert.NotEmpty(ByTable(model, "ORD_Orders").GetDeclaredQueryFilters());
        Assert.NotEmpty(ByTable(model, "ORD_OrderNotifications").GetDeclaredQueryFilters());
        // A-01 (D-131): the customer record is tenant-direct like the
        // order root, WITH the fail-closed filter; its address book is
        // a child via parent and carries none.
        Assert.NotEmpty(ByTable(model, "ORD_Customers").GetDeclaredQueryFilters());

        // Child via parent (classification (c)): no filter of their own —
        // reached only through the filtered parent. ORD_OrderCounters is
        // classification (a) by key, not by filter: it carries NO query filter
        // by design (the DbContext says so explicitly) because it is reached
        // only inside the creation transaction with an explicit tenant — the
        // public plane has no ambient tenant — and its PK is the
        // tenant+branch+date triple itself.
        foreach (var table in new[] { "ORD_OrderItems", "ORD_OrderItemModifiers", "ORD_OrderStatusHistory", "ORD_OrderPayments", "ORD_OrderCounters", "ORD_CustomerAddresses" })
            Assert.Empty(ByTable(model, table).GetDeclaredQueryFilters());
    }

    [Fact]
    public void OrderNumberColumnFitsTheLongestLegalBranchCode()
    {
        // D-115 (N-10): DK-{branchCode}-{yyyyMMdd}-{seq:D4} with an 80-char
        // branch code needs 97 characters; the column is 128. (N-04):
        // AmountRefunded is a D-100 money column like AmountPaid.
        var orders = ByTable(BuildLiveModel(), "ORD_Orders");
        var number = orders.FindProperty("OrderNumber");
        Assert.NotNull(number);
        Assert.Equal(128, number!.GetMaxLength());
        var refunded = orders.FindProperty("AmountRefunded");
        Assert.NotNull(refunded);
        Assert.Equal(18, refunded!.GetPrecision());
        Assert.Equal(2, refunded.GetScale());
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

    /// <summary>Every mapped table with its columns AND their facets (N-12):
    /// store type, max length, precision/scale and required-ness per column,
    /// plus each index's uniqueness and filter and each check constraint's
    /// SQL — the drift classes TableShape cannot see.</summary>
    private static Dictionary<string, string[]> FacetShape(IModel model)
        => model.GetEntityTypes()
            .Where(t => t.GetTableName() is not null)
            .ToDictionary(
                t => t.GetTableName()!,
                t => t.GetProperties()
                    .Select(p => $"col {p.GetColumnName()} : {p.GetColumnType() ?? "-"}"
                        + $" len={p.GetMaxLength()?.ToString() ?? "-"}"
                        + $" prec={p.GetPrecision()?.ToString() ?? "-"}"
                        + $" scale={p.GetScale()?.ToString() ?? "-"}"
                        + $" null={p.IsNullable}")
                    .Concat(t.GetIndexes().Select(i =>
                        $"idx ({string.Join(",", i.Properties.Select(p => p.GetColumnName()))})"
                        + $" unique={i.IsUnique} filter={i.GetFilter() ?? "-"}"))
                    .Concat(t.GetCheckConstraints().Select(c => $"chk {c.Name} : {c.Sql}"))
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToArray(),
                StringComparer.Ordinal);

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

    private static IModel BuildLiveFacetModel()
    {
        // Npgsql options purely to shape the model's store types; building the
        // design-time model never opens a connection (the Tenant suite's
        // migration-script test uses the same device).
        var options = new DbContextOptionsBuilder<OrdersDbContext>()
            .UseNpgsql("Host=localhost;Database=not-used;Username=not-used;Password=<redacted>")
            .Options;
        using var db = new OrdersDbContext(options);
        return db.GetService<IDesignTimeModel>().Model;
    }
}
