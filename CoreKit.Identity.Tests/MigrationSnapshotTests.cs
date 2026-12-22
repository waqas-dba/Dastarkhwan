using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CoreKit.Identity.Tests;

/// <summary>
/// What this protects: the committed Identity migration snapshot stays faithful to the live
/// IdentityDbContext model, so the next hand-written migration is generated from the model
/// everyone thinks exists — the same guard Access and Tenant already carry (DBA-6).
/// Why it matters: Identity's migrations are hand-written and split across two folders
/// (DBA-8: the snapshot lives in CoreKit.Identity/Migrations/ while the newest migrations
/// live in Persistence/Migrations/), which makes silent snapshot drift easier here than
/// anywhere else. The rule under test: every mapped table and column in the snapshot equals
/// the live model's, and RefreshToken keeps the indexes its repository hot paths filter on —
/// the unique TokenHash, and the FamilyId index the family-wide reuse-detection probes and
/// revocations filter on (DBA-4, RefreshTokenRepository).
/// </summary>
public sealed class MigrationSnapshotTests
{
    private const string RefreshTokenEntityName = "CoreKit.Identity.Entities.RefreshToken";
    private const string AuditLogEntityName = "CoreKit.Identity.Entities.IdentityAuditLog";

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
    public void RefreshToken_HasIndexOnFamilyId()
    {
        AssertFamilyIdIndex(BuildSnapshotModel());
        AssertFamilyIdIndex(BuildLiveModel());
    }

    [Fact]
    public void RefreshToken_HasUniqueIndexOnTokenHash()
    {
        AssertTokenHashIndex(BuildSnapshotModel());
        AssertTokenHashIndex(BuildLiveModel());
    }

    /// <summary>
    /// SEC-4: the audit trail's forensic indexes — one account's history
    /// (UserId, CreatedAtUtc) and the whole trail in time order (CreatedAtUtc) —
    /// must exist in both the snapshot and the live model, or forensic queries
    /// scan the append-only table.
    /// </summary>
    [Fact]
    public void IdentityAuditLog_HasForensicIndexes()
    {
        AssertAuditLogIndexes(BuildSnapshotModel());
        AssertAuditLogIndexes(BuildLiveModel());
    }

    /// <summary>
    /// AUTH-PL-07: purpose check constraint, RevokedReason max length and
    /// the unique filtered enrollment-token index exist in BOTH the
    /// committed snapshot and the live model.
    /// </summary>
    [Fact]
    public void AuthPl07_ConstraintsAndIndex_ExistInSnapshotAndLiveModel()
    {
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveFacetModel() })
        {
            var token = model.FindEntityType(RefreshTokenEntityName)!;
            var check = token.GetCheckConstraints()
                .SingleOrDefault(c => c.Name == "CK_Identity_RefreshTokens_Purpose");
            Assert.NotNull(check);
            Assert.Equal("\"Purpose\" IN ('tenant', 'platform')", check!.Sql);
            Assert.Equal(64, token.FindProperty("RevokedReason")!.GetMaxLength());

            var user = model.FindEntityType("CoreKit.Identity.Entities.User")!;
            var index = user.GetIndexes()
                .SingleOrDefault(i => i.Properties.Select(p => p.Name)
                    .SequenceEqual(new[] { "EnrollmentToken" }));
            Assert.NotNull(index);
            Assert.True(index!.IsUnique);
            Assert.Equal("UX_Identity_Users_EnrollmentToken", index.GetDatabaseName());
            Assert.Equal("\"EnrollmentToken\" IS NOT NULL", index.GetFilter());
        }
    }

    /// <summary>
    /// A-1: the NormalizedEmail canonical check constraint
    /// (20261221191100) exists in BOTH snapshot and live model with
    /// the ASCII-scoped SQL, so model/snapshot/migration cannot drift.
    /// </summary>
    [Fact]
    public void NormalizedEmailCanonicalCheck_ExistsInSnapshotAndLiveModel()
    {
        foreach (var model in new[] { BuildSnapshotModel(), BuildLiveFacetModel() })
        {
            var user = model.FindEntityType("CoreKit.Identity.Entities.User")!;
            var check = user.GetCheckConstraints()
                .SingleOrDefault(c => c.Name == "CK_Identity_Users_NormalizedEmailCanonical");
            Assert.NotNull(check);
            Assert.Equal(
                "octet_length(\"Email\") <> length(\"Email\") OR \"NormalizedEmail\" = upper(trim(\"Email\"))",
                check!.Sql);
        }
    }

    private static void AssertAuditLogIndexes(IModel model)
    {
        var audit = model.FindEntityType(AuditLogEntityName);
        Assert.NotNull(audit);
        Assert.Equal("Identity_AuditLogs", audit!.GetTableName());

        var byUser = audit.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "UserId", "CreatedAtUtc" }));
        Assert.NotNull(byUser);
        Assert.False(byUser!.IsUnique);
        Assert.Equal("IX_Identity_AuditLogs_UserId_CreatedAtUtc", byUser.GetDatabaseName());

        var byTime = audit.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "CreatedAtUtc" }));
        Assert.NotNull(byTime);
        Assert.False(byTime!.IsUnique);
        Assert.Equal("IX_Identity_AuditLogs_CreatedAtUtc", byTime.GetDatabaseName());
    }

    private static void AssertFamilyIdIndex(IModel model)
    {
        var token = model.FindEntityType(RefreshTokenEntityName);
        Assert.NotNull(token);

        var index = token!.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "FamilyId" }));

        Assert.NotNull(index);
        Assert.False(index!.IsUnique);
    }

    private static void AssertTokenHashIndex(IModel model)
    {
        var token = model.FindEntityType(RefreshTokenEntityName);
        Assert.NotNull(token);

        var index = token!.GetIndexes()
            .FirstOrDefault(i => i.Properties.Select(p => p.Name).SequenceEqual(new[] { "TokenHash" }));

        Assert.NotNull(index);
        Assert.True(index!.IsUnique);
        Assert.Equal("UX_Identity_RefreshTokens_TokenHash", index.GetDatabaseName());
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
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql("Host=localhost;Database=not-used;Username=not-used;Password=<redacted>")
            .Options;
        using var db = new IdentityDbContext(options);
        return db.GetService<IDesignTimeModel>().Model;
    }

    private static IModel BuildSnapshotModel()
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new IdentityDbContext(options);
        var migrationsAssembly = db.GetService<IMigrationsAssembly>();
        return migrationsAssembly.ModelSnapshot!.Model;
    }

    private static IModel BuildLiveModel()
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var db = new IdentityDbContext(options);
        return db.Model;
    }
}
