using CoreKit.Tenant.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CoreKit.Tenant.Tests;

/// <summary>
/// What this protects: the committed Tenant migration snapshot stays faithful to the live TenantDbContext model
/// for everything a snapshot can show, the transactional outbox is actually mapped (table, columns, primary
/// key, indexes) with no foreign key to the tenant, and the live model keeps the TenantMember query filter
/// that excludes soft-deleted members.
/// Why it matters: the outbox model shipped before its migration. If the snapshot and the live model disagree,
/// the next generated migration would contain changes nobody asked for (or silently miss the outbox table), and
/// a foreign key to TENANT_Tenants would delete a tenant's undelivered events with the tenant row. A query
/// filter is runtime EF query behavior, not a schema object, so its loss never shows up as a pending model
/// change. EF Core does not serialize query filters into migration snapshots at all (verified by scaffold
/// probes against every filter shape - combined, named and plain - D-083): the snapshot line a04b927 once
/// hand-restored came from an older EF generation and D-079's regeneration dropped it for good. The filter
/// guarantee is therefore pinned where it actually lives - the live model's effective filter (both legs),
/// backed behaviorally by TenantQueryFilterTests - and the snapshot side asserts the mapping precondition
/// the filter depends on: TenantMember is mapped with a nullable RemovedAt.
/// The rule under test (see TenantDbContext.OnModelCreating, TenantOutboxMessage and the
/// 20261116100911_AddTenantOutboxSchema migration): TENANT_OutboxMessages carries every TenantOutboxMessage
/// property, its primary key is EventId, the per-tenant sequence index is unique, there is no tenant FK, and
/// TenantMember keeps its combined RemovedAt == null + current-tenant filter in the live model.
/// </summary>
public sealed class MigrationSnapshotTests
{
    private const string OutboxEntityName = "CoreKit.Tenant.Entities.TenantOutboxMessage";
    private const string TenantEntityName = "CoreKit.Tenant.Entities.TenantEntity";
    private const string MemberEntityName = "CoreKit.Tenant.Entities.TenantMember";

    private const string OutboxTable = "TENANT_OutboxMessages";
    private const string TenantTable = "TENANT_Tenants";

    [Fact]
    public void RemovingTenantSlugCanBeDowngradedForMultipleTenants()
    {
        // Generate SQL only; no database connection is opened. The fallback is derived per row
        // from the stable tenant ID so the historical unique slug index can be recreated.
        var options = new DbContextOptionsBuilder<TenantDbContext>()
            .UseNpgsql("Host=localhost;Database=not-used;Username=not-used;Password=not-used")
            .Options;
        using var db = new TenantDbContext(options);
        var migrator = db.GetService<IMigrator>();

        var script = migrator.GenerateScript(
            fromMigration: "20261203051846_RemoveTenantSlug",
            toMigration: "20261122175828_AddSchemasForSingleDb");

        Assert.Contains("tenant-", script, StringComparison.Ordinal);
        Assert.Contains("REPLACE(\"Id\"::text, '-', '')", script, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX", script, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly (string Name, Type ClrType, bool Nullable, int? MaxLength)[] OutboxColumns =
    {
        ("EventId", typeof(Guid), false, null),
        ("TenantId", typeof(Guid), false, null),
        ("Sequence", typeof(long), false, null),
        ("EventType", typeof(string), false, 100),
        ("SchemaVersion", typeof(int), false, null),
        ("SubjectUserId", typeof(Guid?), true, null),
        ("MembershipGeneration", typeof(long?), true, null),
        ("PayloadJson", typeof(string), false, 4000),
        ("OccurredAt", typeof(DateTime), false, null),
        ("CreatedAt", typeof(DateTime), false, null),
        ("Status", typeof(TenantOutboxStatus), false, 20),
        ("AttemptCount", typeof(int), false, null),
        ("NextAttemptAt", typeof(DateTime), false, null),
        ("LeaseOwner", typeof(string), true, 100),
        ("LeaseExpiresAt", typeof(DateTime?), true, null),
        ("LastAttemptAt", typeof(DateTime?), true, null),
        ("DeliveredAt", typeof(DateTime?), true, null),
        ("DeadLetteredAt", typeof(DateTime?), true, null),
        ("LastError", typeof(string), true, 2000)
    };

    /// <summary>
    /// The committed snapshot is generated from the live model. This compares table and column names only; the
    /// query filter and the outbox constraints are asserted separately below.
    /// </summary>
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

    /// <summary>
    /// A query filter is runtime query behavior, so its loss never appears as a pending model change. The live
    /// model must keep excluding soft-deleted members (and other tenants' members); the committed snapshot
    /// cannot carry a query filter under EF Core (D-083), so its side asserts the mapping the filter needs.
    /// </summary>
    [Fact]
    public void TenantMember_KeepsTheSoftDeleteQueryFilter()
    {
        AssertSnapshotMemberMapping(BuildSnapshotModel());
        AssertEffectiveMemberFilter(BuildLiveModel());
    }

    [Fact]
    public void TenantEntity_HasRequired_LastEventSequence()
    {
        AssertLastEventSequence(BuildSnapshotModel());
        AssertLastEventSequence(BuildLiveModel());
    }

    [Fact]
    public void TenantOutboxMessage_IsMappedToTheOutboxTable_WithEveryColumn()
    {
        AssertOutboxTable(BuildSnapshotModel(), snapshot: true);
        AssertOutboxTable(BuildLiveModel(), snapshot: false);
    }

    [Fact]
    public void TenantOutboxMessage_HasPrimaryKeyOnEventId()
    {
        AssertPrimaryKey(BuildSnapshotModel());
        AssertPrimaryKey(BuildLiveModel());
    }

    [Fact]
    public void TenantOutboxMessage_HasTheSequenceAndClaimScanIndexes()
    {
        AssertIndexes(BuildSnapshotModel());
        AssertIndexes(BuildLiveModel());
    }

    [Fact]
    public void TenantOutboxMessage_HasNoForeignKeyToTheTenantTable()
    {
        AssertNoTenantForeignKey(BuildSnapshotModel());
        AssertNoTenantForeignKey(BuildLiveModel());
    }

    /// <summary>
    /// The snapshot side of the filter guarantee: TenantMember must stay mapped with a nullable RemovedAt,
    /// the precondition the live soft-delete leg depends on. EF Core writes no query filter into a snapshot
    /// (D-083), so a declared filter is neither expected nor asserted here.
    /// </summary>
    private static void AssertSnapshotMemberMapping(IModel model)
    {
        var member = model.FindEntityType(MemberEntityName);
        Assert.NotNull(member);

        var removedAt = member!.FindProperty("RemovedAt");
        Assert.NotNull(removedAt);
        Assert.True(removedAt!.IsNullable, "RemovedAt must stay nullable for the soft-delete filter to work.");
    }

    /// <summary>
    /// The live model's effective TenantMember filter must contain BOTH legs D-081 composed into it: the
    /// soft-delete leg (RemovedAt tested against null; a filter meaning "removed" fails) and the tenant leg
    /// (TenantId compared to the context's CurrentTenantId). Losing either leg - by a replacing second
    /// HasQueryFilter call or an edit - fails here even though no schema change would ever surface it.
    /// </summary>
    private static void AssertEffectiveMemberFilter(IModel model)
    {
        var member = model.FindEntityType(MemberEntityName);
        Assert.NotNull(member);

        var removedAt = member!.FindProperty("RemovedAt");
        Assert.NotNull(removedAt);
        Assert.True(removedAt!.IsNullable, "RemovedAt must stay nullable for the soft-delete filter to work.");

        var filters = member.GetDeclaredQueryFilters();
        Assert.NotEmpty(filters);

        var expression = string.Join(" ", filters.Select(f => f.Expression!.ToString()));

        Assert.Contains("RemovedAt", expression, StringComparison.Ordinal);
        Assert.True(
            expression.Contains("== null", StringComparison.Ordinal),
            $"The TenantMember query filter must exclude soft-deleted rows (RemovedAt == null). Actual: {expression}");

        Assert.Contains("TenantId", expression, StringComparison.Ordinal);
        Assert.True(
            expression.Contains("CurrentTenantId", StringComparison.Ordinal),
            $"The TenantMember query filter must keep the fail-closed tenant leg (TenantId == CurrentTenantId). Actual: {expression}");
    }

    private static void AssertLastEventSequence(IModel model)
    {
        var tenant = model.FindEntityType(TenantEntityName);
        Assert.NotNull(tenant);

        var sequence = tenant!.FindProperty("LastEventSequence");
        Assert.NotNull(sequence);
        Assert.Equal(typeof(long), sequence!.ClrType);
        Assert.False(sequence.IsNullable);
        Assert.Equal(TenantTable, tenant.GetTableName());
    }

    private static void AssertOutboxTable(IModel model, bool snapshot)
    {
        var outbox = model.FindEntityType(OutboxEntityName);
        Assert.NotNull(outbox);
        Assert.Equal(OutboxTable, outbox!.GetTableName());

        var actual = outbox.GetProperties()
            .ToDictionary(
                p => p.Name,
                p => (ClrType: p.ClrType, Nullable: p.IsNullable, MaxLength: p.GetMaxLength()),
                StringComparer.Ordinal);

        Assert.Equal(OutboxColumns.Length, actual.Count);

        foreach (var (name, clrType, nullable, maxLength) in OutboxColumns)
        {
            Assert.True(actual.ContainsKey(name), $"The outbox table is missing the '{name}' column.");

            // The snapshot stores a value-converted property under its provider type, so the enum column
            // reads back as string there and as the enum in the live model.
            var expectedType = snapshot && clrType.IsEnum ? typeof(string) : clrType;

            Assert.Equal(expectedType, actual[name].ClrType);
            Assert.Equal(nullable, actual[name].Nullable);
            Assert.Equal(maxLength, actual[name].MaxLength);
        }
    }

    private static void AssertPrimaryKey(IModel model)
    {
        var outbox = model.FindEntityType(OutboxEntityName);
        Assert.NotNull(outbox);

        var primaryKey = outbox!.FindPrimaryKey();
        Assert.NotNull(primaryKey);
        Assert.Equal(new[] { "EventId" }, primaryKey!.Properties.Select(p => p.Name).ToArray());
    }

    private static void AssertIndexes(IModel model)
    {
        var outbox = model.FindEntityType(OutboxEntityName);
        Assert.NotNull(outbox);

        var sequence = outbox!.GetIndexes()
            .FirstOrDefault(i => i.GetDatabaseName() == "UX_TENANT_OutboxMessages_Tenant_Sequence");
        Assert.NotNull(sequence);
        Assert.True(sequence!.IsUnique);
        Assert.Equal(new[] { "TenantId", "Sequence" }, sequence.Properties.Select(p => p.Name).ToArray());

        var claimScan = outbox.GetIndexes()
            .FirstOrDefault(i => i.GetDatabaseName() == "IX_TENANT_OutboxMessages_Status_NextAttempt");
        Assert.NotNull(claimScan);
        Assert.False(claimScan!.IsUnique);
        Assert.Equal(new[] { "Status", "NextAttemptAt" }, claimScan.Properties.Select(p => p.Name).ToArray());
    }

    private static void AssertNoTenantForeignKey(IModel model)
    {
        var outbox = model.FindEntityType(OutboxEntityName);
        Assert.NotNull(outbox);

        // A tenant-deletion event must outlive its tenant row, so no FK may cascade it away.
        Assert.Empty(outbox!.GetForeignKeys());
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

    private static IModel BuildLiveFacetModel()
    {
        // Npgsql options purely to shape the model's store types; building the
        // design-time model never opens a connection (the Tenant suite's
        // migration-script test uses the same device). IDesignTimeModel: the
        // full model, which carries the index filters and check metadata the
        // runtime model strips (D-070).
        var options = new DbContextOptionsBuilder<TenantDbContext>()
            .UseNpgsql("Host=localhost;Database=not-used;Username=not-used;Password=<redacted>")
            .Options;
        using var db = new TenantDbContext(options);
        return db.GetService<IDesignTimeModel>().Model;
    }

    private static IModel BuildSnapshotModel()
    {
        var options = new DbContextOptionsBuilder<TenantDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new TenantDbContext(options);
        var migrationsAssembly = db.GetService<IMigrationsAssembly>();
        return migrationsAssembly.ModelSnapshot!.Model;
    }

    private static IModel BuildLiveModel()
    {
        var options = new DbContextOptionsBuilder<TenantDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new TenantDbContext(options);
        return db.Model;
    }
}
