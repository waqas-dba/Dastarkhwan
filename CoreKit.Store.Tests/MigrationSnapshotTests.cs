using CoreKit.Store.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// What this protects: the committed Store migration snapshot stays faithful to the live
/// StoreDbContext model — the same guard Access and Tenant already carry (DBA-6).
/// Why it matters: Store's migrations are hand-written and carry raw check-constraint SQL
/// whose wording is provider-portability-critical (the ST-03 CAST lesson); drift between
/// the snapshot and the live model would silently change what the next migration
/// scaffolds. The rule under test: every mapped table and column in the snapshot equals
/// the live model's, and STO_BranchHours keeps its database backstops in both models —
/// including CK_STO_BranchHours_NonZeroLength, the OpenTime &lt;&gt; CloseTime check that
/// backs the service's zero-length-interval rejection (DBA-9).
/// </summary>
public sealed class MigrationSnapshotTests
{
    private const string BranchHoursEntityName = "CoreKit.Store.Domain.BranchHours";
    private const string NonZeroLengthCheck = "CK_STO_BranchHours_NonZeroLength";

    /// <summary>
    /// The committed snapshot is generated from the live model. If they drift, the next migration would
    /// contain changes nobody asked for (or miss the ones they did).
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

    [Fact]
    public void BranchHours_HasTheNonZeroLengthCheckConstraint()
    {
        AssertNonZeroLengthCheck(BuildSnapshotModel());
        AssertNonZeroLengthCheck(BuildLiveModel());
    }

    private static void AssertNonZeroLengthCheck(IModel model)
    {
        var hours = model.FindEntityType(BranchHoursEntityName);
        Assert.NotNull(hours);

        var check = hours!.GetCheckConstraints()
            .FirstOrDefault(c => c.Name == NonZeroLengthCheck);

        Assert.NotNull(check);
        Assert.Contains("\"OpenTime\"", check!.Sql, StringComparison.Ordinal);
        Assert.Contains("\"CloseTime\"", check.Sql, StringComparison.Ordinal);
        Assert.Contains("<>", check.Sql, StringComparison.Ordinal);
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
        var options = new DbContextOptionsBuilder<StoreDbContext>()
            .UseNpgsql("Host=localhost;Database=not-used;Username=not-used;Password=<redacted>")
            .Options;
        using var db = new StoreDbContext(options);
        return db.GetService<IDesignTimeModel>().Model;
    }

    private static IModel BuildSnapshotModel()
    {
        var options = new DbContextOptionsBuilder<StoreDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new StoreDbContext(options);
        var migrationsAssembly = db.GetService<IMigrationsAssembly>();
        return migrationsAssembly.ModelSnapshot!.Model;
    }

    private static IModel BuildLiveModel()
    {
        var options = new DbContextOptionsBuilder<StoreDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new StoreDbContext(options);
        // The design-time model, NOT db.Model: the runtime model is read-optimized and
        // EF Core strips check-constraint metadata from it — GetCheckConstraints throws
        // InvalidOperationException on it and directs callers here (this is the failure
        // CI #176 reported). The design-time model is the same live model in full form,
        // so the snapshot-parity comparison above is unaffected by the switch.
        return db.GetService<IDesignTimeModel>().Model;
    }
}
